// NoteManifest.cs - 本工具写过的笔记清单 / manifest of the note files this tool has written
// 用途 / purpose:
//   R2-01 / R2-02 / R2-10：渲染层不再「按名字模式猜哪些文件是自己写的」。
//   每次成功渲染后把本轮写出的文件名落盘，下一次只清理「上一份清单里有、本轮清单里没有」的文件，
//   并且在删除前先移到 <out>\_state\trash\<时间戳>\ 下（可回收），绝不直接删。
//   The renderer no longer guesses ownership from file names. After every successful render the note names it wrote
//   are persisted; the next run only cleans files that were in the previous manifest and are absent from the new one,
//   and it moves them into <out>\_state\trash\<timestamp>\ instead of deleting them outright.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace FastDiskInfo
{
    internal sealed class NoteManifest
    {
        internal int Version = 1;
        internal string VolumeId = string.Empty;
        internal string VolumeTag = string.Empty;
        internal string RenderedAt = string.Empty;
        internal long InventoryLines;
        internal string[] Notes = new string[0];

        internal static string PathFor(string stateDir, string volumeId)
        {
            return Path.Combine(stateDir, volumeId + ".notes.json");
        }

        internal static NoteManifest Load(string path)
        {
            try
            {
                if (!File.Exists(path)) return null;
                string text = File.ReadAllText(path, Encoding.UTF8);
                string trimmed = text.Trim();
                if (trimmed.Length < 2 || trimmed[0] != '{' || trimmed[trimmed.Length - 1] != '}') return null;

                var m = new NoteManifest();
                m.VolumeId = Json.GetString(text, "volumeId", string.Empty);
                m.VolumeTag = Json.GetString(text, "volumeTag", string.Empty);
                m.RenderedAt = Json.GetString(text, "renderedAt", string.Empty);
                m.InventoryLines = Json.GetLong(text, "inventoryLines", 0);
                List<string> notes = Json.GetStringArray(text, "notes");
                m.Notes = notes == null ? new string[0] : notes.ToArray();
                return m;
            }
            catch (Exception ex)
            {
                Log.Warn("[manifest] 读取失败，按无清单处理 / cannot read the manifest, treating as absent: " + ex.Message);
                return null;
            }
        }

        internal static void Save(string path, string volumeId, string volumeTag, long inventoryLines, IEnumerable<string> notes)
        {
            var sb = new StringBuilder();
            sb.Append("{\n");
            sb.Append("  \"version\": 1,\n");
            sb.Append("  \"volumeId\": ").Append(Json.Quote(volumeId)).Append(",\n");
            sb.Append("  \"volumeTag\": ").Append(Json.Quote(volumeTag)).Append(",\n");
            sb.Append("  \"renderedAt\": ").Append(Json.Quote(ScanStateFile.NowUtcIso())).Append(",\n");
            sb.Append("  \"timeZone\": \"UTC\",\n");
            sb.Append("  \"inventoryLines\": ").Append(inventoryLines.ToString(CultureInfo.InvariantCulture)).Append(",\n");
            sb.Append("  \"notes\": [\n");
            var list = new List<string>(notes);
            list.Sort(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < list.Count; i++)
            {
                sb.Append("    ").Append(Json.Quote(list[i]));
                if (i + 1 < list.Count) sb.Append(',');
                sb.Append('\n');
            }
            sb.Append("  ]\n}\n");

            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                string temp = path + ".tmp";
                File.WriteAllText(temp, sb.ToString(), new UTF8Encoding(false));
                if (File.Exists(path))
                {
                    try { File.Replace(temp, path, null); }
                    catch (Exception)
                    {
                        File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
                        try { File.Delete(temp); } catch { }
                    }
                }
                else
                {
                    File.Move(temp, path);
                }
            }
            catch (Exception ex)
            {
                Log.Warn("[manifest] 写入失败 / cannot write the manifest: " + ex.GetType().Name + ": " + ex.Message);
            }
        }
    }
}
