using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace DiskDesk
{
    internal static class WindowsPowerShell
    {
        public static string Run(string script, int? timeoutMilliseconds = null, IReadOnlyDictionary<string, string> parameters = null)
        {
            if (timeoutMilliseconds.HasValue && timeoutMilliseconds.Value <= 0)
                throw new ArgumentOutOfRangeException("timeoutMilliseconds");
            using (var process = Process.Start(Prepare(script, parameters)))
            {
                Task<string> output = process.StandardOutput.ReadToEndAsync();
                Task<string> error = process.StandardError.ReadToEndAsync();
                if (timeoutMilliseconds.HasValue && !process.WaitForExit(timeoutMilliseconds.Value))
                {
                    // The query can finish between the timed wait and Kill.
                    try { process.Kill(); }
                    catch (InvalidOperationException) { if (!process.HasExited) throw; }
                    catch (System.ComponentModel.Win32Exception) { if (!process.HasExited) throw; }
                    process.WaitForExit();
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

        internal static ProcessStartInfo Prepare(string script, IReadOnlyDictionary<string, string> parameters)
        {
            const string setup = "$ErrorActionPreference = 'Stop'\n$WarningPreference = 'SilentlyContinue'\n" +
                "$ProgressPreference = 'SilentlyContinue'\n[Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)\n" +
                "$env:PSModulePath = Join-Path $PSHOME 'Modules'\n";
            var shell = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
            var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(setup + script));
            var start = new ProcessStartInfo(shell, "-NoLogo -NoProfile -NonInteractive -EncodedCommand " + encoded)
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8, WorkingDirectory = Environment.SystemDirectory
            };
            var inherited = new List<string>();
            start.EnvironmentVariables["PSModulePath"] = Path.Combine(Path.GetDirectoryName(shell), "Modules");
            foreach (string key in start.EnvironmentVariables.Keys)
                if (key.StartsWith("DISKDESK_", StringComparison.OrdinalIgnoreCase)) inherited.Add(key);
            foreach (var key in inherited) start.EnvironmentVariables.Remove(key);
            if (parameters != null)
            {
                foreach (var parameter in parameters)
                {
                    if (!Regex.IsMatch(parameter.Key, @"\ADISKDESK_[A-Z][A-Z0-9_]{0,47}\z", RegexOptions.CultureInvariant) ||
                        parameter.Value == null || parameter.Value.Length > 1024)
                        throw new ArgumentException("无效的 Windows 命令参数。");
                    foreach (var character in parameter.Value)
                        if (Char.IsControl(character)) throw new ArgumentException("Windows 命令参数包含控制字符。");
                    start.EnvironmentVariables.Add(parameter.Key, parameter.Value);
                }
            }
            return start;
        }
    }
}
