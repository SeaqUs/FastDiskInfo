// AutoStart.cs - 开机自启（HKCU Run 键）/ start with Windows through the HKCU Run key
// 为什么走 HKCU Run / why the HKCU Run key:
//   要求是「像其他软件那样」由 exe 自己写注册表，用户双击即可启停，不需要任何安装脚本。
//   HKCU 下的 Run 键只影响当前用户、不需要管理员权限，任务管理器「启动」页也能看到并单独开关它。
//   The requirement is for the exe itself to write the registry like any other application, so a plain double click
//   toggles it and no installation script is ever needed. The HKCU Run key only affects the current user, needs no
//   administrator rights, and shows up in the Task Manager "Startup" page where it can be switched off separately.
// 分层 / layering:
//   AutoStartLogic 是纯函数层（拼命令行、判等幂等），完全不碰注册表，因此自检可以充分覆盖；
//   AutoStartManager 才是真正读写注册表的那一层，读不到时优雅降级而不是抛异常。
//   AutoStartLogic is the pure function layer (building the command line, judging idempotency) and never touches the
//   registry, so the self test can cover it fully; AutoStartManager is the layer that really reads and writes the
//   registry, and degrades gracefully instead of throwing when the read is not permitted.
using System;
using System.IO;
using System.Text;
using Microsoft.Win32;

namespace FastDiskInfo
{
    // 纯函数层：命令行的拼接与等幂判定 / the pure function layer: building the command line and judging idempotency
    internal static class AutoStartLogic
    {
        // Run 键下的值名 / the value name under the Run key
        internal const string ValueName = "FastDiskInfo";
        // 注册表路径（相对 HKEY_CURRENT_USER）/ the registry path, relative to HKEY_CURRENT_USER
        internal const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";

        // 把 exe 路径与输出根拼成 Run 值数据 / build the Run value data from the exe path and the output root
        // 形如 / shape: "C:\FastDiskInfo\FastDiskInfo.exe" --daemon --out "C:\FastDiskInfo"
        internal static string BuildCommandLine(string exePath, string outRoot)
        {
            string exe = NormalizePathForQuote(exePath);
            if (exe.Length == 0) return string.Empty;

            string root = NormalizePathForQuote(outRoot);

            var sb = new StringBuilder();
            // exe 一律加引号：路径里有空格时 Windows 会把它当成两个参数
            // the exe path is always quoted: with a space in it Windows would split it into two arguments
            sb.Append('"').Append(exe).Append('"');
            sb.Append(" --daemon");
            if (root.Length > 0)
            {
                sb.Append(" --out \"").Append(root).Append('"');
            }
            return sb.ToString();
        }

        // 命令行等幂判定：忽略大小写、忽略引号外的多余空白 / idempotency: ignore the letter case and redundant
        // whitespace outside the quotes, so the same input always compares equal to what was written earlier
        internal static bool CommandLineMatches(string existing, string expected)
        {
            if (string.IsNullOrEmpty(existing) || string.IsNullOrEmpty(expected)) return false;
            string a = NormalizeForCompare(existing);
            string b = NormalizeForCompare(expected);
            return a.Length > 0 && a.Length == b.Length && string.Equals(a, b, StringComparison.Ordinal);
        }

        // 从 Run 值数据里取出 exe 路径（首个引号段，或首个空白分隔的记号），供状态查询显示
        // take the exe path out of the Run value (the first quoted segment, else the first space separated token)
        // so the status command can show which file would actually be started
        internal static string ExtractExePath(string value)
        {
            if (string.IsNullOrEmpty(value)) return string.Empty;
            string s = value.Trim();
            if (s.Length == 0) return string.Empty;

            if (s[0] == '"')
            {
                int end = s.IndexOf('"', 1);
                if (end > 1) return s.Substring(1, end - 1);
                return s.Substring(1);
            }

            int space = s.IndexOf(' ');
            return space < 0 ? s : s.Substring(0, space);
        }

        // 路径清洗：去首尾空白与多余尾反斜杠，裸盘符补回根（并以双反斜杠表示）以便放进引号
        // path cleanup: trim, drop redundant trailing separators, and repair a bare drive root (written as a doubled
        // backslash) so it can safely live inside quotes without swallowing the closing quote
        private static string NormalizePathForQuote(string raw)
        {
            if (raw == null) return string.Empty;
            string s = raw.Trim();
            if (s.Length == 0) return string.Empty;

            // 带引号进来时先剥掉引号 / strip one pair of surrounding quotes if the caller passed them
            if (s.Length >= 2 && s[0] == '"' && s[s.Length - 1] == '"') s = s.Substring(1, s.Length - 2).Trim();
            if (s.Length == 0) return string.Empty;

            // 去掉尾部反斜杠：引号前的反斜杠会被当成转义符，把结束引号吞掉
            // drop trailing backslashes: a backslash right before a closing quote is read as an escape and eats the quote
            while (s.Length > 1 && (s[s.Length - 1] == '\\' || s[s.Length - 1] == '/'))
            {
                s = s.Substring(0, s.Length - 1);
            }

            // 裸盘符 C: 在这里补成根目录形式并用双反斜杠表达，例如 "C:\\"
            // a bare drive such as C: becomes a root directory written with a doubled backslash, for example "C:\\"
            if (s.Length == 2 && s[1] == ':') return s + "\\\\";

            return s;
        }

        // 比较用的归一化：折叠引号之外的连续空白并统一小写 / comparison normalization: collapse runs of whitespace
        // outside the quoted segments and lower the letter case
        private static string NormalizeForCompare(string text)
        {
            var sb = new StringBuilder(text.Length);
            bool inQuotes = false;
            bool pendingSpace = false;

            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (c == '"')
                {
                    if (pendingSpace && sb.Length > 0) { sb.Append(' '); pendingSpace = false; }
                    inQuotes = !inQuotes;
                    sb.Append(c);
                    continue;
                }
                if (!inQuotes && char.IsWhiteSpace(c))
                {
                    pendingSpace = true;
                    continue;
                }
                if (pendingSpace && sb.Length > 0) { sb.Append(' '); pendingSpace = false; }
                sb.Append(c);
            }

            return sb.ToString().ToLowerInvariant();
        }
    }

    // 自启状态快照（只读）/ a read-only snapshot of the auto start state
    internal sealed class AutoStartStatus
    {
        // 注册表是否读得出来 / whether the registry could be read at all
        internal bool Readable;
        // 是否已经装了自启 / whether the auto start entry exists
        internal bool Installed;
        // 注册表里的原始值数据 / the raw value data as found in the registry
        internal string Raw = string.Empty;
        // 值数据里指向的 exe 路径 / the exe path the value points at
        internal string ExePath = string.Empty;
        // 该 exe 当前是否存在 / whether that exe exists right now
        internal bool ExeExists;
        // 读取失败时的原因（成功时为空）/ the reason a read failed, empty on success
        internal string Error = string.Empty;
    }

    // 注册表层：查询 / 安装 / 卸载 / the registry layer: query, install and uninstall
    internal static class AutoStartManager
    {
        // 只读查询当前状态；读不了时返回 Readable=false 而不是抛异常
        // query the current state read only; an unreadable registry yields Readable=false instead of an exception
        internal static AutoStartStatus Query()
        {
            var st = new AutoStartStatus();
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(AutoStartLogic.RunKeyPath, false))
                {
                    st.Readable = true;
                    if (key == null) return st;

                    object raw = key.GetValue(AutoStartLogic.ValueName, null);
                    if (raw == null) return st;

                    st.Installed = true;
                    st.Raw = raw as string;
                    if (st.Raw == null) st.Raw = raw.ToString();
                    st.ExePath = AutoStartLogic.ExtractExePath(st.Raw);
                    if (st.ExePath.Length > 0)
                    {
                        try { st.ExeExists = File.Exists(st.ExePath); }
                        catch { st.ExeExists = false; }
                    }
                }
            }
            catch (Exception ex)
            {
                // 沙箱或受限令牌下读注册表会被拒：这里明确降级，绝不把上层拖垮
                // a sandbox or a restricted token refuses the read: degrade explicitly instead of breaking the caller
                st.Readable = false;
                st.Installed = false;
                st.Error = ex.GetType().Name + ": " + ex.Message;
            }
            return st;
        }

        // 安装：写 Run 值；内容相同则什么都不做，内容不同则覆盖
        // install: write the Run value; identical contents are a no-op, anything different is overwritten
        internal static bool Install(string exePath, string outRoot, out string message, out string written)
        {
            string expected = AutoStartLogic.BuildCommandLine(exePath, outRoot);
            written = expected;
            message = null;

            if (string.IsNullOrEmpty(expected))
            {
                message = "无法拼出启动命令行（exe 路径为空）/ cannot build the command line, the exe path is empty";
                return false;
            }

            AutoStartStatus before = Query();
            if (!before.Readable)
            {
                // 读不了就无法判定幂等，但写入仍可能成功，所以按「尽力写入」处理并在文本里说明
                // an unreadable registry prevents the idempotency check; the write may still work, so try it and say so
                message = null;
            }
            else if (before.Installed && AutoStartLogic.CommandLineMatches(before.Raw, expected))
            {
                message = "已安装，内容未变 / already installed, contents unchanged";
                return true;
            }

            try
            {
                using (RegistryKey key = Registry.CurrentUser.CreateSubKey(AutoStartLogic.RunKeyPath))
                {
                    if (key == null)
                    {
                        message = "无法打开 HKCU 的 Run 键 / cannot open the Run key under HKCU";
                        return false;
                    }
                    key.SetValue(AutoStartLogic.ValueName, expected, RegistryValueKind.String);
                }
            }
            catch (Exception ex)
            {
                message = "写入注册表失败 / cannot write the registry: " + ex.GetType().Name + ": " + ex.Message;
                return false;
            }

            // 回读校验：写进去了才算成功 / read back: only a value that is really there counts as success
            AutoStartStatus after = Query();
            if (!after.Readable)
            {
                message = "已写入，但回读注册表被拒绝，无法校验 / written, but the read back was refused so it is unverified: " + after.Error;
                return true;
            }
            if (!after.Installed || !AutoStartLogic.CommandLineMatches(after.Raw, expected))
            {
                message = "回读校验失败，注册表内容与预期不符 / read back mismatch, the registry does not hold the expected value";
                return false;
            }

            message = before.Installed
                ? "已覆盖原有内容（内容有变化）/ updated the existing entry, the contents changed"
                : "已安装 / installed";
            return true;
        }

        // 卸载：删除 Run 值；本来就不存在时报「未安装」而不是失败
        // uninstall: delete the Run value; a missing entry is reported as "not installed" rather than as an error
        internal static bool Uninstall(out string message)
        {
            message = null;

            AutoStartStatus before = Query();
            if (!before.Readable)
            {
                message = "读取注册表被拒绝 / cannot read the registry: " + before.Error;
                return false;
            }
            if (!before.Installed)
            {
                message = "未安装 / not installed";
                return true;
            }

            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(AutoStartLogic.RunKeyPath, true))
                {
                    if (key != null) key.DeleteValue(AutoStartLogic.ValueName, false);
                }
            }
            catch (Exception ex)
            {
                message = "删除注册表项失败 / cannot delete the registry value: " + ex.GetType().Name + ": " + ex.Message;
                return false;
            }

            AutoStartStatus after = Query();
            if (after.Readable && after.Installed)
            {
                message = "删除后仍然存在，请手动检查 / the entry is still present after deletion, please check it by hand";
                return false;
            }

            message = "已卸载 / uninstalled";
            return true;
        }
    }
}
