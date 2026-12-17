using System.Diagnostics;

namespace NetFlowGlass.Services;

public static class StartupTaskHelper
{
    private const string TaskName = "TrafficMonitor_AutoStart";
    private const string LegacyTaskName = "NetFlowGlass_AutoStart";

    public static bool IsAutoStartEnabled()
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "schtasks.exe",
                Arguments = $"/Query /TN \"{TaskName}\"",
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            using var proc = Process.Start(psi);
            proc?.WaitForExit(3000);
            return proc?.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    public static void RemoveLegacyTaskIfPresent()
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "schtasks.exe",
                Arguments = $"/Delete /TN \"{LegacyTaskName}\" /F",
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            using var proc = Process.Start(psi);
            proc?.WaitForExit(2500);
        }
        catch { }
    }

    public static bool SetAutoStart(bool enable, string exePath, out string message)
    {
        try
        {
            RemoveLegacyTaskIfPresent();

            string args = enable
                ? $"/Create /TN \"{TaskName}\" /TR \"\\\"{exePath}\\\" --minimized\" /SC ONLOGON /RL HIGHEST /F"
                : $"/Delete /TN \"{TaskName}\" /F";

            var psi = new ProcessStartInfo
            {
                FileName = "schtasks.exe",
                Arguments = args,
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            using var proc = Process.Start(psi);
            if (proc == null)
            {
                message = "无法调用系统计划任务工具";
                return false;
            }

            string err = proc.StandardError.ReadToEnd();
            proc.WaitForExit(4000);
            if (proc.ExitCode == 0)
            {
                message = enable ? "已开启开机静默自启（免 UAC 弹窗）" : "已关闭开机自启";
                return true;
            }

            message = string.IsNullOrWhiteSpace(err) ? "需要管理员权限才能设置计划任务" : err.Trim();
            return false;
        }
        catch (Exception ex)
        {
            message = ex.Message;
            return false;
        }
    }
}
