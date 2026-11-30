// IconPack.cs - 多尺寸 ICO 容器的写入 / writing the multi size ICO container
// 为什么需要它 / why this exists:
//   一次只存一张位图的 ICO 在任务管理器的大图标视图里会被整体拉伸，边缘发糊；Windows Vista 起的 ICO 允许每个尺寸
//   各带一份 PNG 数据，系统按要显示的尺寸挑最合适的那一份，256 像素尤其只能用 PNG（BMP 条目的尺寸字段只有一个字节）。
//   本文件手写 ICONDIR + 各尺寸 ICONDIRENTRY + PNG 数据块，不依赖任何第三方库，也不依赖 System.Drawing 的图标写出
//   能力（.NET 的老版本没有这个能力）。
//   An ICO that holds a single bitmap gets stretched in the Task Manager large-icon view and looks blurry. Since Vista an
//   ICO may carry one PNG payload per size and Windows picks the entry that matches the size it is drawing; the 256 pixel
//   entry can only be PNG, because the width and height fields of an entry are single bytes. This file writes the ICONDIR,
//   one ICONDIRENTRY per size and the PNG payloads by hand: no third party library and none of the icon writing support
//   that old versions of System.Drawing simply do not have.
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;

namespace FastDiskInfo
{
    // ICO 容器写入 / the ICO container writer
    internal static class IconPack
    {
        // ICONDIR 固定 6 字节，每个 ICONDIRENTRY 固定 16 字节
        // ICONDIR is always 6 bytes and every ICONDIRENTRY is always 16 bytes
        internal const int DirectorySize = 6;
        internal const int EntrySize = 16;
        // 允许的最大条目数：条目数在 ICONDIR 里是双字节，但实际用不到那么多
        // the entry count is a 16 bit field in the ICONDIR; this ceiling only guards silly inputs
        internal const int MaxImages = 255;

        // 位图 -> PNG 字节 / bitmap to PNG bytes
        internal static byte[] EncodePng(Bitmap bitmap)
        {
            if (bitmap == null) throw new ArgumentNullException("bitmap");
            using (var stream = new MemoryStream())
            {
                bitmap.Save(stream, ImageFormat.Png);
                return stream.ToArray();
            }
        }

        // 按给定尺寸顺序打包成 ICO / pack the payloads into an ICO, in the order of the given sizes
        // sizes 与 pngs 必须一一对应；尺寸 256 在目录项里写成 0，这是格式规定而不是笔误
        // sizes and pngs must line up one to one; a size of 256 is written as 0 in the directory entry because that
        // field is a single byte, which is what the format prescribes rather than a mistake here
        internal static byte[] BuildIco(IList<int> sizes, IList<byte[]> pngs)
        {
            if (sizes == null) throw new ArgumentNullException("sizes");
            if (pngs == null) throw new ArgumentNullException("pngs");
            if (sizes.Count != pngs.Count) throw new ArgumentException("sizes and pngs must have the same length / 尺寸与数据数量必须一致");
            if (sizes.Count == 0) throw new ArgumentException("an ICO needs at least one image / ICO 至少需要一张图");
            if (sizes.Count > MaxImages) throw new ArgumentException("too many images for one ICO / 单个 ICO 的图片太多");

            int headerBytes = DirectorySize + EntrySize * sizes.Count;

            using (var stream = new MemoryStream())
            using (var writer = new BinaryWriter(stream))
            {
                // ICONDIR：保留字 0、类型 1（图标）、图片数 / the ICONDIR: reserved 0, type 1 (icon), image count
                writer.Write((ushort)0);
                writer.Write((ushort)1);
                writer.Write((ushort)sizes.Count);

                int offset = headerBytes;
                for (int i = 0; i < sizes.Count; i++)
                {
                    int size = sizes[i];
                    byte[] payload = pngs[i];
                    if (payload == null || payload.Length == 0)
                    {
                        throw new ArgumentException("image " + i.ToString() + " has no payload / 第 " + i.ToString() + " 张图没有数据");
                    }
                    if (size < 1 || size > 256)
                    {
                        throw new ArgumentException("icon size out of range: " + size.ToString());
                    }
                    // 宽高各一字节，256 写 0 / width and height are one byte each, so 256 is written as 0
                    writer.Write((byte)(size >= 256 ? 0 : size));
                    writer.Write((byte)(size >= 256 ? 0 : size));
                    writer.Write((byte)0);      // 调色板颜色数，32 位真彩用 0 / palette count, 0 for 32 bit colour
                    writer.Write((byte)0);      // 保留 / reserved
                    writer.Write((ushort)1);    // 色平面 / colour planes
                    writer.Write((ushort)32);   // 每像素位数 / bits per pixel
                    writer.Write((uint)payload.Length);
                    writer.Write((uint)offset);
                    offset += payload.Length;
                }

                // 目录之后紧跟各尺寸的 PNG 数据块 / the entry table is followed by the PNG payloads themselves
                for (int i = 0; i < pngs.Count; i++) writer.Write(pngs[i]);
                writer.Flush();
                return stream.ToArray();
            }
        }

        // 回读校验：把刚写出的 ICO 再解析一遍，条目数、每块偏移与长度都必须自洽
        // read back check: parse the ICO that was just written, so the entry count and every offset and length must
        // agree with the bytes actually present
        internal static void ValidateIco(byte[] ico, int expectedCount)
        {
            if (ico == null) throw new ArgumentNullException("ico");
            if (ico.Length < DirectorySize) throw new InvalidDataException("ICO shorter than its directory / ICO 比目录还短");
            int reserved = BitConverter.ToUInt16(ico, 0);
            int type = BitConverter.ToUInt16(ico, 2);
            int count = BitConverter.ToUInt16(ico, 4);
            if (reserved != 0) throw new InvalidDataException("ICO reserved field is not zero / ICO 保留字不是 0");
            if (type != 1) throw new InvalidDataException("ICO type is not 1 / ICO 类型不是 1");
            if (count != expectedCount) throw new InvalidDataException("ICO entry count " + count.ToString() + " but " + expectedCount.ToString() + " were packed / ICO 条目数与打包数不符");
            if (ico.Length < DirectorySize + EntrySize * count) throw new InvalidDataException("ICO truncated in its entry table / ICO 条目表被截断");

            for (int i = 0; i < count; i++)
            {
                int at = DirectorySize + EntrySize * i;
                int length = BitConverter.ToInt32(ico, at + 8);
                int offset = BitConverter.ToInt32(ico, at + 12);
                if (length <= 0) throw new InvalidDataException("ICO entry " + i.ToString() + " is empty / 该条目没有数据");
                if (offset < DirectorySize + EntrySize * count || offset + length > ico.Length)
                {
                    throw new InvalidDataException("ICO entry " + i.ToString() + " points outside the file / 该条目的偏移越界");
                }
            }
        }
    }
}
