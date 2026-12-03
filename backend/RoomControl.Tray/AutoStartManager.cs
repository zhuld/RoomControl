using System;
using System.Diagnostics;
using System.IO;
using Microsoft.Win32;

namespace RoomControl.Tray
{
    internal static class AutoStartManager
    {
        public static bool IsEnabled()
        {
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(TrayConstants.AutoStartRegistryKey, false))
                {
                    return key != null && key.GetValue(TrayConstants.AutoStartRegistryValueName) != null;
                }
            }
            catch (Exception ex)
            {
                TrayLog.Error("读取开机自启动设置失败。", ex);
                return false;
            }
        }

        public static bool SetEnabled(bool enabled, string? trayExecutablePath = null)
        {
            try
            {
                using (var key = Registry.CurrentUser.CreateSubKey(TrayConstants.AutoStartRegistryKey))
                {
                    if (key == null)
                    {
                        return false;
                    }

                    if (enabled)
                    {
                        var executable = string.IsNullOrWhiteSpace(trayExecutablePath)
                            ? Process.GetCurrentProcess().MainModule?.FileName
                            : trayExecutablePath;
                        if (string.IsNullOrEmpty(executable) || !File.Exists(executable))
                        {
                            return false;
                        }

                        key.SetValue(TrayConstants.AutoStartRegistryValueName, "\"" + executable + "\" --autostart");
                    }
                    else
                    {
                        key.DeleteValue(TrayConstants.AutoStartRegistryValueName, false);
                    }
                }

                return true;
            }
            catch (Exception ex)
            {
                TrayLog.Error("更新开机自启动设置失败。", ex);
                return false;
            }
        }
    }
}
