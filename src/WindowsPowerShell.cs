using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading.Tasks;

namespace DiskDesk
{
    internal static class WindowsPowerShell
    {
        public static string Value(string value)
        {
            return "[Text.Encoding]::UTF8.GetString([Convert]::FromBase64String('" +
                Convert.ToBase64String(Encoding.UTF8.GetBytes(value)) + "'))";
        }

        public static string Run(string script, int? timeoutMilliseconds = null)
        {
            const string setup = "$ErrorActionPreference = 'Stop'\n$WarningPreference = 'SilentlyContinue'\n" +
                "$ProgressPreference = 'SilentlyContinue'\n[Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)\n";
            var shell = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
            var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(setup + script));
            var start = new ProcessStartInfo(shell, "-NoLogo -NoProfile -NonInteractive -EncodedCommand " + encoded)
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8, WorkingDirectory = Environment.SystemDirectory
            };
            using (var process = Process.Start(start))
            {
                Task<string> output = process.StandardOutput.ReadToEndAsync();
                Task<string> error = process.StandardError.ReadToEndAsync();
                if (timeoutMilliseconds.HasValue && !process.WaitForExit(timeoutMilliseconds.Value))
                {
                    if (!process.HasExited) process.Kill();
                    throw new TimeoutException("Windows 查询超时。");
                }
                process.WaitForExit();
                if (process.ExitCode != 0)
                {
                    string message = error.Result.Trim();
                    if (message.Length > 1500) message = message.Substring(0, 1500);
                    throw new InvalidOperationException("Windows 返回错误（" + process.ExitCode + "）。 " + message);
                }
                return output.Result.Trim();
            }
        }
    }
}
