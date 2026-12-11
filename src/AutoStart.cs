using System;
using System.IO;
using System.Text;
using Microsoft.Win32;

namespace FontSwap
{
    /// <summary>
    /// 管理"登录时自动恢复字体"这一项：登记 HKCU 的 Run 启动项，并部署高优先级后台脚本。
    /// 脚本只负责在登录后重新跑一次 --apply，本身不碰注册表以外的东西。
    /// </summary>
    internal static class AutoStart
    {
        private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string RunValueName = "WinFontReplacerAutoRestore";
        private const string ScriptName = "auto-restore.ps1";

        /// <summary>后台脚本的落盘位置，和程序数据目录一致。</summary>
        public static string ScriptPath
        {
            get { return Path.Combine(AppPaths.DataDirectory, ScriptName); }
        }

        /// <summary>是否已登记开机启动项（以注册表实际状态为准）。</summary>
        public static bool IsEnabled
        {
            get
            {
                try
                {
                    using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RunKeyPath, false))
                    {
                        if (key == null)
                        {
                            return false;
                        }
                        return key.GetValue(RunValueName, null) != null;
                    }
                }
                catch
                {
                    return false;
                }
            }
        }

        /// <summary>开启：写出高优先级脚本并登记启动项。</summary>
        public static void Enable()
        {
            string script = ScriptPath;
            WriteScript(script);

            using (RegistryKey key = Registry.CurrentUser.CreateSubKey(RunKeyPath))
            {
                if (key == null)
                {
                    throw new InvalidOperationException("无法写入开机启动项。");
                }
                key.SetValue(RunValueName, BuildCommand(script), RegistryValueKind.String);
            }
        }

        /// <summary>关闭：只删启动项，脚本文件留着方便排查。</summary>
        public static void Disable()
        {
            using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RunKeyPath, true))
            {
                if (key != null)
                {
                    key.DeleteValue(RunValueName, false);
                }
            }
        }

        /// <summary>
        /// 已开启时把脚本与启动项命令刷新成当前版本：老的部署用的是普通优先级 powershell 命令行，
        /// 升级后打开一次程序就会自动换成 start /high 形式。
        /// </summary>
        public static void RefreshScript()
        {
            try
            {
                if (!IsEnabled)
                {
                    return;
                }

                string script = ScriptPath;
                WriteScript(script);

                string desired = BuildCommand(script);
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RunKeyPath, true))
                {
                    if (key == null)
                    {
                        return;
                    }
                    string current = key.GetValue(RunValueName, null) as string;
                    if (!string.Equals(current, desired, StringComparison.OrdinalIgnoreCase))
                    {
                        key.SetValue(RunValueName, desired, RegistryValueKind.String);
                    }
                }
            }
            catch
            {
            }
        }

        /// <summary>cmd 的 start /high 让 powershell 一创建就是高优先级，脚本里再兜底设一次。</summary>
        private static string BuildCommand(string script)
        {
            return "cmd.exe /c start \"\" /high /min powershell.exe -NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"" + script + "\"";
        }

        private static void WriteScript(string path)
        {
            try
            {
                string dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                {
                    Directory.CreateDirectory(dir);
                }
                // 带 BOM：Windows PowerShell 5.1 在没有 BOM 时会按 ANSI 解析中文。
                File.WriteAllText(path, ScriptTemplate, new UTF8Encoding(true));
            }
            catch (Exception ex)
            {
                throw new IOException("无法写出自动恢复脚本：" + ex.Message, ex);
            }
        }

        private const string ScriptTemplate =
@"# WinFontReplacer 登录自动恢复：重启后把当前字体重新应用一次。
# 由程序自动生成，请勿手改；要关闭它，在程序里取消勾选""登录时自动恢复字体""即可。
$ErrorActionPreference = ""SilentlyContinue""

# 高优先级兜底：启动项已经用 start /high，这里再设一次防止被回落。
try { (Get-Process -Id $PID).PriorityClass = ""High"" } catch {}

$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$log = Join-Path $root ""auto-restore.log""
$stamp = Get-Date -Format ""s""

# 找程序本体：数据目录、上级目录（便携版）、用户目录依次尝试。
$exe = Join-Path $root ""WinFontReplacer.exe""
if (-not (Test-Path $exe)) {
  $candidates = @(
    (Join-Path (Split-Path -Parent $root) ""WinFontReplacer.exe""),
    (Join-Path $env:LOCALAPPDATA ""WinFontReplacer\WinFontReplacer.exe""),
    (Join-Path $env:ProgramData ""WinFontReplacer\WinFontReplacer.exe"")
  )
  foreach ($candidate in $candidates) {
    if (Test-Path $candidate) { $exe = $candidate; break }
  }
}
if (-not (Test-Path $exe)) {
  ""$stamp skip: no exe"" | Out-File -FilePath $log -Append -Encoding UTF8
  exit 0
}

# 没有备份说明用户回退过，此时不应该再自动应用。
$bk = Get-ItemProperty -Path ""HKCU:\Software\WinFontReplacer\Backup"" -ErrorAction SilentlyContinue
if (-not $bk) {
  ""$stamp skip: no backup"" | Out-File -FilePath $log -Append -Encoding UTF8
  exit 0
}

$name = $bk.AppliedFont
if (-not $name) {
  ""$stamp skip: no font"" | Out-File -FilePath $log -Append -Encoding UTF8
  exit 0
}

# 等资源管理器起来，否则 WM_SETTINGCHANGE 广播没人接收。
for ($i = 0; $i -lt 40; $i++) {
  if (Get-Process -Name explorer -ErrorAction SilentlyContinue) { break }
  Start-Sleep -Milliseconds 500
}

# 程序是 GUI 子系统，用 & 调用不会等待，必须走进程对象拿真实退出码。
$psi = New-Object System.Diagnostics.ProcessStartInfo
$psi.FileName = $exe
$psi.Arguments = '--apply ""' + $name + '"" --icon'
$psi.UseShellExecute = $false
$psi.CreateNoWindow = $true
try {
  $proc = [System.Diagnostics.Process]::Start($psi)
  $proc.WaitForExit()
  $code = $proc.ExitCode
} catch {
  $code = ""error""
}
""$stamp apply exit=$code font=$name"" | Out-File -FilePath $log -Append -Encoding UTF8
";
    }
}
