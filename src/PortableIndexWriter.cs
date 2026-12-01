// PortableIndexWriter.cs - 盘内索引的写侧（阶段 3b-1：写入基础 + 开关联动，不接线跳过逻辑）
// PortableIndexWriter.cs - the write side of the on-volume index (stage 3b-1: writing plus the switch, no skip wiring)
// 规格来源 / spec: C:\DeepSeekHarness\qq-bridge\state\agents\fdi-portable-index-design.md
// 设计要点 / design notes:
//   1) 开关关 = **一个字节都不写卷根**。这条是硬约束，用两层保证：调用方先看磁盘上的判定，本文件第一行也再判一次
//      （双保险，避免将来接线时有人只在调用方漏判）。
//      Switch off means not one byte is written to the volume root. That is a hard rule with two layers: the caller checks
//      the disk verdict first and this file re-checks it before doing anything, so a future caller that forgets cannot
//      leak a write.
//   2) 原子：先在 <卷根>\fastdiskinfo-index.tmp\ 里把四个成员全部写完（每个文件内部也是先 .tmp 再 rename），
//      最后把整个目录 rename 成 fastdiskinfo-index。中途拔盘/异常只会留下 .tmp 目录，正式的 fastdiskinfo-index
//      要么是上一份完整的，要么根本没有——绝不会出现半截目录。
//      Atomic: all four members are written inside <root>\fastdiskinfo-index.tmp\ first (each file also goes .tmp then
//      rename), and only then is the whole directory renamed to fastdiskinfo-index. An unplug or an exception in the
//      middle leaves only a .tmp directory; the real fastdiskinfo-index is either the previous complete one or absent,
//      never half written.
//   3) 三道安全闸（规格第五节）：空间闸（可用空间 < 3 倍索引体积则跳过）、只读闸（网络盘/只读/无法建目录则跳过且不报错）、
//      信任闸（不可信时由调用方决定覆盖重建；本文件只负责「开关开就写」，覆盖是 rename 的自然结果）。
//      Three safety gates from section five: the space gate (skip when the free space is below three times the index),
//      the read only gate (network volume, read only, or a directory that cannot be created; skip without an error) and the
//      trust gate (the caller decides about rebuilding; this file only writes when the switch is on, and rebuilding falls
//      out of the rename naturally).
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace FastDiskInfo
{
    // 写一次盘内索引所需的全部输入（由扫描收尾处组装）
    // everything one write needs, assembled at the end of a scan
    internal sealed class PortableIndexWriteOptions
    {
        // 卷根，形如 "E:" 或 "E:\" / the volume root, "E:" or "E:\"
        internal string VolumeRoot = string.Empty;
        // 期望的卷身份（写进 manifest 的指纹来自它）/ the expected volume identity, whose fingerprint goes into the manifest
        internal PortableIndexExpectation Expectation;
        // 开关是否打开（配置 portableIndex.enabled）/ whether the switch is on, from portableIndex.enabled
        internal bool SwitchEnabled;
        // 本机索引里这一卷的产物路径 / the local index artefacts for this volume
        internal string LocalInventoryPath = string.Empty;
        internal string LocalStatePath = string.Empty;
        internal string LocalNotesDir = string.Empty;
        // 写进 manifest 的卷目录名（与设备端 notes 子目录同名）/ the volume directory name recorded in the manifest
        internal string VolumeDirName = string.Empty;
        internal string ToolVersion = string.Empty;
    }

    // 写入结果：为什么写/为什么没写，一律如实带出来（日志与自检都看它）
    // the write result carries why it wrote or why it did not; both the log and the self test read it
    internal sealed class PortableIndexWriteResult
    {
        internal bool Attempted;
        internal bool Written;
        // 跳过原因码：ok / switch-off / readonly-network / readonly-cannot-create / space / missing-local / error
        // the skip reason code, one of the values above
        internal string Code = "ok";
        internal string Detail = string.Empty;
        internal long Bytes;
        internal long Entries;
        internal long Notes;

        internal string DescribeOneLine()
        {
            return string.Format(CultureInfo.InvariantCulture,
                "portableWrite attempted={0} written={1} code={2} entries={3} notes={4} bytes={5} detail='{6}'",
                Attempted, Written, Code, Entries, Notes, Bytes, Detail);
        }
    }

    internal static class PortableIndexWriter
    {
        // 暂存目录：与正式目录同卷同级，rename 才是原子的
        // the staging directory sits next to the real one on the same volume, which is what makes the rename atomic
        internal const string StagingDirName = "fastdiskinfo-index.tmp";
        internal const string BackupDirName = "fastdiskinfo-index.old";

        // 空间闸的倍数：可用空间必须 >= 3 倍「要写的体积」（规格第五节第一条）
        // the space gate factor: the free space must be at least three times the bytes to be written
        internal const int SpaceFactor = 3;

        // ---- 测试钩子（仅自检使用，生产绝不设置）/ test hooks, used by the self test only ----
        // 短路空间闸：用来证明「拦住写入的确实是空间闸」（打开后同一场景必须写成功）
        // short circuits the space gate, proving that this very gate is what blocked the write
        internal static bool SkipSpaceCheckForTest;
        // 伪造可用空间：用来在真实磁盘空间充足的情况下造出「空间不足」场景
        // fakes the free space so an "out of space" scenario can be built on a disk that actually has plenty
        internal static long FreeSpaceOverrideForTest = -1;
        // 伪造驱动器类型：用来在固定盘上造出「网络盘」场景
        // fakes the drive type so a network volume scenario can be built on a fixed disk
        internal static DriveType? ForcedDriveTypeForTest;

        internal static PortableIndexWriteResult Write(PortableIndexWriteOptions opt)
        {
            var result = new PortableIndexWriteResult();
            if (opt == null)
            {
                result.Code = "error";
                result.Detail = "no options";
                return result;
            }

            // ---- 硬约束的第一层：开关关 → 立刻返回，绝不碰卷根 ---- / layer one of the hard rule: switch off, return now
            if (!opt.SwitchEnabled)
            {
                result.Code = "switch-off";
                result.Detail = "配置 portableIndex.enabled=false，不写盘内索引 / the switch is off, nothing is written";
                Log.Info("[portable] 开关关闭，不写盘内索引 / the switch is off, no on-volume index is written");
                return result;
            }
            result.Attempted = true;

            string volumeRoot = opt.VolumeRoot ?? string.Empty;
            if (string.IsNullOrEmpty(volumeRoot))
            {
                result.Code = "error";
                result.Detail = "empty volume root";
                return result;
            }

            try
            {
                // ---- 只读闸（1/2）：网络盘一律不写 ---- / read only gate, part one: never write a network volume
                DriveType type = ResolveDriveType(volumeRoot);
                if (type == DriveType.Network)
                {
                    result.Code = "readonly-network";
                    result.Detail = "网络盘不写盘内索引 / network volumes never get an on-volume index";
                    Log.Info("[portable] 只读闸：网络盘，跳过写入 / read only gate: network volume, skipping: " + volumeRoot);
                    return result;
                }

                string targetDir = PortableIndex.DirFor(volumeRoot);
                string stagingDir = Path.Combine(Path.GetDirectoryName(targetDir), StagingDirName);
                string backupDir = Path.Combine(Path.GetDirectoryName(targetDir), BackupDirName);

                // ---- 只读闸（2/3）：目标名字被一个**文件**占了（卷根只读、权限不足、或别的程序用这个名）→ 跳过 ----
                // 先判这一条再建暂存目录：否则失败会落到「发布」那一步，日志里就说不清到底卡在哪道闸上。
                // ---- read only gate, part two of three: the target name is taken by a FILE (read only volume, no rights, or
                // something else owns the name) so skip early. Checking before creating the staging directory keeps a
                // failure from surfacing at publish time, where the log would no longer say which gate stopped it.
                if (File.Exists(targetDir) && !Directory.Exists(targetDir))
                {
                    result.Code = "readonly-cannot-create";
                    result.Detail = "卷根上已有同名的文件，无法在上面建目录 / a file already occupies the directory name: " + targetDir;
                    Log.Info("[portable] 只读闸：" + result.Detail);
                    return result;
                }

                // ---- 只读闸（3/3）：无法建目录（只读卷、无权限）→ 跳过，不抛 ---- 
                // ---- read only gate, part three: a directory that cannot be created (read only, no rights), skip without throwing
                try
                {
                    CleanupDirTree(stagingDir);
                    Directory.CreateDirectory(stagingDir);
                    CleanupDirTree(backupDir);
                }
                catch (Exception ex)
                {
                    result.Code = "readonly-cannot-create";
                    result.Detail = "无法在卷根创建目录，跳过写入 / cannot create the directory on the volume root, skipping: " +
                                    ex.GetType().Name + ": " + ex.Message;
                    Log.Info("[portable] 只读闸：" + result.Detail);
                    CleanupDirTree(stagingDir);
                    return result;
                }

                // ---- 本机产物必须齐：缺清单或状态就写不出完整索引，直接跳过（不是错误）----
                // ---- the local artefacts must exist; without an inventory or a state there is no complete index to copy ----
                if (!File.Exists(opt.LocalInventoryPath) || !File.Exists(opt.LocalStatePath))
                {
                    result.Code = "missing-local";
                    result.Detail = "本机索引产物不全，跳过写入 / local index artefacts are incomplete: inventory=" +
                                    File.Exists(opt.LocalInventoryPath) + " state=" + File.Exists(opt.LocalStatePath);
                    Log.Info("[portable] " + result.Detail);
                    CleanupDirTree(stagingDir);
                    return result;
                }

                // ---- 空间闸：要写的体积 x 3 必须放得下 ---- / space gate: three times the payload must fit
                long needed = EstimateBytes(opt);
                long available = ResolveFreeSpace(volumeRoot);
                bool spaceOk = SkipSpaceCheckForTest || available < 0 || available >= needed * SpaceFactor;
                if (!spaceOk)
                {
                    result.Code = "space";
                    result.Detail = string.Format(CultureInfo.InvariantCulture,
                        "空间不足，跳过写入 / not enough space: available={0} needed={1} (x{2})", available, needed, SpaceFactor);
                    Log.Info("[portable] 空间闸：" + result.Detail);
                    CleanupDirTree(stagingDir);
                    return result;
                }

                // ---- 写暂存目录：每个文件先 .tmp 再 rename；清单最后写（它要记录前两者的 SHA-256）----
                // ---- fill the staging directory: every file goes .tmp then rename, and the manifest comes last because
                // it records the SHA-256 of the other two
                string invTarget = Path.Combine(stagingDir, PortableIndex.InventoryName);
                CopyFileAtomic(opt.LocalInventoryPath, invTarget);
                string stateTarget = Path.Combine(stagingDir, PortableIndex.StateName);
                CopyFileAtomic(opt.LocalStatePath, stateTarget);

                string notesRoot = Path.Combine(stagingDir, PortableIndex.NotesName);
                long notesCopied = 0;
                long noteBytes = 0;
                if (!string.IsNullOrEmpty(opt.LocalNotesDir) && Directory.Exists(opt.LocalNotesDir))
                {
                    // 笔记树整棵拷进去，层级与设备端一致：notes\<卷目录名>\...
                    // the whole notes tree is copied with the same hierarchy as the device side: notes\<volume dir>\...
                    string destRoot = Path.Combine(notesRoot, opt.VolumeDirName);
                    Directory.CreateDirectory(destRoot);
                    foreach (string file in Directory.GetFiles(opt.LocalNotesDir, "*", SearchOption.AllDirectories))
                    {
                        string rel = file.Substring(opt.LocalNotesDir.Length).TrimStart('\\', '/');
                        string dst = Path.Combine(destRoot, rel);
                        string dstDir = Path.GetDirectoryName(dst);
                        if (!string.IsNullOrEmpty(dstDir) && !Directory.Exists(dstDir)) Directory.CreateDirectory(dstDir);
                        CopyFileAtomic(file, dst);
                        notesCopied++;
                        try { noteBytes += new FileInfo(dst).Length; } catch { }
                    }
                }
                else
                {
                    // 笔记目录不存在也要建出空目录：读侧的信任闸要求 notes 目录存在（五条拍板之一「含笔记」）
                    // an empty notes directory is still created, because the read side requires the notes directory to
                    // exist (one of the five decisions is that the index carries the notes)
                    Directory.CreateDirectory(notesRoot);
                }

                long entries = Inventory.CountLines(invTarget);
                long invBytes = new FileInfo(invTarget).Length;
                long stateBytes = new FileInfo(stateTarget).Length;
                string invSha = PortableIndex.Sha256OfFile(invTarget);
                string stateSha = PortableIndex.Sha256OfFile(stateTarget);

                string manifest = BuildManifest(opt, entries, notesCopied, invSha, invBytes, stateSha, stateBytes);
                string manifestTarget = Path.Combine(stagingDir, PortableIndex.ManifestName);
                WriteTextAtomic(manifestTarget, manifest);

                // ---- 发布：暂存目录 rename 成正式目录；旧的先让位，失败可回滚 ---- 
                // ---- publish: rename the staging directory into place; the old one steps aside first so it can roll back
                bool movedOld = false;
                try
                {
                    if (Directory.Exists(targetDir))
                    {
                        CleanupDirTree(backupDir);
                        Directory.Move(targetDir, backupDir);
                        movedOld = true;
                    }
                    Directory.Move(stagingDir, targetDir);
                }
                catch (Exception ex)
                {
                    if (movedOld && !Directory.Exists(targetDir))
                    {
                        try { Directory.Move(backupDir, targetDir); } catch { }
                    }
                    result.Code = "error";
                    result.Detail = "发布失败，旧索引已回滚 / publishing failed and the old index was restored: " +
                                    ex.GetType().Name + ": " + ex.Message;
                    Log.Warn("[portable] " + result.Detail);
                    CleanupDirTree(stagingDir);
                    return result;
                }
                CleanupDirTree(backupDir);

                // ---- 目录属性：Hidden + System（规格第二条）/ the directory gets Hidden and System
                SetHiddenSystem(targetDir, result);

                result.Written = true;
                result.Code = "ok";
                result.Entries = entries;
                result.Notes = notesCopied;
                result.Bytes = invBytes + stateBytes + noteBytes + manifest.Length;
                result.Detail = "写入完成 / written: " + targetDir;
                Log.Info("[portable] " + result.DescribeOneLine());
                return result;
            }
            catch (Exception ex)
            {
                // 任何意外都只记日志并如实上报：写侧失败绝不能让扫描与渲染失败
                // any surprise is logged and reported only: a failed write must never fail the scan or the render
                result.Code = "error";
                result.Detail = ex.GetType().Name + ": " + ex.Message;
                Log.Warn("[portable] 写入盘内索引失败（已忽略）/ writing the on-volume index failed and was ignored: " + result.Detail);
                return result;
            }
        }

        // 需要写多少字节的粗估：本机清单 + 状态 + 笔记树体积
        // a rough estimate of the payload: the local inventory, the state and the notes tree
        private static long EstimateBytes(PortableIndexWriteOptions opt)
        {
            long total = 0;
            try { if (File.Exists(opt.LocalInventoryPath)) total += new FileInfo(opt.LocalInventoryPath).Length; } catch { }
            try { if (File.Exists(opt.LocalStatePath)) total += new FileInfo(opt.LocalStatePath).Length; } catch { }
            try
            {
                if (!string.IsNullOrEmpty(opt.LocalNotesDir) && Directory.Exists(opt.LocalNotesDir))
                {
                    foreach (string file in Directory.GetFiles(opt.LocalNotesDir, "*", SearchOption.AllDirectories))
                    {
                        try { total += new FileInfo(file).Length; } catch { }
                    }
                }
            }
            catch { }
            // 至少按 1 字节算：空盘时空间闸不该因为「需要 0 字节」而失去意义
            // never below one byte, so the gate keeps its meaning on an empty payload
            return total <= 0 ? 1 : total;
        }

        private static DriveType ResolveDriveType(string volumeRoot)
        {
            if (ForcedDriveTypeForTest.HasValue) return ForcedDriveTypeForTest.Value;
            try
            {
                string root = volumeRoot;
                if (root.Length >= 2 && root[1] == ':') return new DriveInfo(root.Substring(0, 1)).DriveType;
                return DriveType.Fixed;
            }
            catch
            {
                return DriveType.Unknown;
            }
        }

        private static long ResolveFreeSpace(string volumeRoot)
        {
            if (FreeSpaceOverrideForTest >= 0) return FreeSpaceOverrideForTest;
            try
            {
                string root = volumeRoot;
                if (root.Length >= 2 && root[1] == ':') return new DriveInfo(root.Substring(0, 1)).AvailableFreeSpace;
                return -1;   // 非盘符路径（自检里的假卷）：拿不到就用 -1 表示「未知」，空间闸放行
            }
            catch
            {
                return -1;
            }
        }

        // 目录加 Hidden + System；设不上不算写入失败，但必须如实记日志（属性影响的是「用户在资源管理器里看不看得见」）
        // marks the directory Hidden and System; failing to do so is not a write failure but must be logged honestly,
        // because the attributes are exactly what hides the directory from Explorer
        private static void SetHiddenSystem(string dir, PortableIndexWriteResult result)
        {
            try
            {
                FileAttributes want = FileAttributes.Directory | FileAttributes.Hidden | FileAttributes.System;
                File.SetAttributes(dir, want);
                FileAttributes got = File.GetAttributes(dir);
                bool ok = (got & FileAttributes.Hidden) != 0 && (got & FileAttributes.System) != 0;
                if (!ok)
                {
                    result.Detail = result.Detail + " | 属性未生效 / attributes did not stick: " + got;
                    Log.Warn("[portable] 目录属性未生效 / the directory attributes did not stick: " + got);
                }
            }
            catch (Exception ex)
            {
                result.Detail = result.Detail + " | 属性设置失败 / cannot set the attributes: " + ex.Message;
                Log.Warn("[portable] 设置目录 Hidden+System 失败 / cannot set Hidden+System: " + ex.GetType().Name + ": " + ex.Message);
            }
        }

        // manifest 文本：字段与读侧 PortableIndex.Detect 的读法一一对应，顺序也照读侧的闸门顺序排
        // the manifest text; its fields and their order mirror what PortableIndex.Detect reads
        private static string BuildManifest(PortableIndexWriteOptions opt, long entries, long notes,
            string inventorySha, long inventoryBytes, string stateSha, long stateBytes)
        {
            var sb = new StringBuilder();
            sb.Append("{\n");
            sb.Append("  \"formatVersion\": ").Append(PortableIndex.FormatVersion.ToString(CultureInfo.InvariantCulture)).Append(",\n");
            sb.Append("  \"toolVersion\": ").Append(Json.Quote(opt.ToolVersion ?? string.Empty)).Append(",\n");
            sb.Append("  \"machine\": ").Append(Json.Quote(SafeMachineName())).Append(",\n");
            sb.Append("  \"builtAt\": ").Append(Json.Quote(ScanStateFile.NowUtcIso())).Append(",\n");
            sb.Append("  \"volumeFingerprint\": ").Append(Json.Quote(opt.Expectation == null ? string.Empty : opt.Expectation.ResolveFingerprint())).Append(",\n");
            sb.Append("  \"volumeSerial\": ").Append(Json.Quote(opt.Expectation == null ? string.Empty : opt.Expectation.Serial)).Append(",\n");
            sb.Append("  \"volumeLabel\": ").Append(Json.Quote(opt.Expectation == null ? string.Empty : opt.Expectation.Label)).Append(",\n");
            sb.Append("  \"volumeFileSystem\": ").Append(Json.Quote(opt.Expectation == null ? string.Empty : opt.Expectation.FileSystem)).Append(",\n");
            sb.Append("  \"volumeTotalSize\": ").Append((opt.Expectation == null ? 0 : opt.Expectation.TotalSize).ToString(CultureInfo.InvariantCulture)).Append(",\n");
            sb.Append("  \"volumeDir\": ").Append(Json.Quote(opt.VolumeDirName ?? string.Empty)).Append(",\n");
            sb.Append("  \"entries\": ").Append(entries.ToString(CultureInfo.InvariantCulture)).Append(",\n");
            sb.Append("  \"notes\": ").Append(notes.ToString(CultureInfo.InvariantCulture)).Append(",\n");
            sb.Append("  \"inventorySha256\": ").Append(Json.Quote(inventorySha)).Append(",\n");
            sb.Append("  \"inventoryBytes\": ").Append(inventoryBytes.ToString(CultureInfo.InvariantCulture)).Append(",\n");
            sb.Append("  \"stateSha256\": ").Append(Json.Quote(stateSha)).Append(",\n");
            sb.Append("  \"stateBytes\": ").Append(stateBytes.ToString(CultureInfo.InvariantCulture)).Append("\n");
            sb.Append("}\n");
            return sb.ToString();
        }

        private static string SafeMachineName()
        {
            try { return Environment.MachineName; }
            catch { return string.Empty; }
        }

        // 拷一个文件：先写 <目标>.tmp 再 rename，目标已存在时覆盖
        // copies one file through <target>.tmp and a rename, replacing an existing target
        private static void CopyFileAtomic(string source, string target)
        {
            string temp = target + ".tmp";
            File.Copy(source, temp, true);
            if (File.Exists(target)) File.Delete(target);
            File.Move(temp, target);
        }

        private static void WriteTextAtomic(string target, string text)
        {
            string temp = target + ".tmp";
            File.WriteAllText(temp, text, new UTF8Encoding(false));
            if (File.Exists(target)) File.Delete(target);
            File.Move(temp, target);
        }

        // 删一整棵目录：先清掉 Hidden/System/ReadOnly，否则某些情况下删不掉
        // removes a whole directory tree, clearing Hidden/System/ReadOnly first because they can block deletion
        private static void CleanupDirTree(string dir)
        {
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return;
            try
            {
                foreach (string file in Directory.GetFiles(dir, "*", SearchOption.AllDirectories))
                {
                    try { File.SetAttributes(file, FileAttributes.Normal); } catch { }
                }
                foreach (string sub in Directory.GetDirectories(dir, "*", SearchOption.AllDirectories))
                {
                    try { File.SetAttributes(sub, FileAttributes.Directory); } catch { }
                }
                File.SetAttributes(dir, FileAttributes.Directory);
            }
            catch { }
            try { Directory.Delete(dir, true); } catch (Exception ex) { Log.Warn("[portable] 清理暂存目录失败 / cannot clean the staging directory: " + ex.Message); }
        }
    }
}
