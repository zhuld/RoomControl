using System;
using System.Diagnostics;
using System.IO;
using Microsoft.Win32;

namespace RoomControl.Tray
{
    /// <summary>通过注册表管理托盘程序的开机自启动设置。</summary>
    internal static class AutoStartManager
    {
        /// <summary>查询开机自启动是否已启用。</summary>
        /// <returns>若已启用返回 <c>true</c>。</returns>
        public static bool IsEnabled()
        {
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(TrayConstants.AutoStartRegistryKey, false))
                {
                    return key != null && key.GetValue(TrayConstants.AutoStartRegistryValueName) != null;
                }
            }
            // ex：当前捕获并用于诊断的异常对象。
            catch (Exception ex)
            {
                TrayLog.Error("读取开机自启动设置失败。", ex);
                return false;
            }
        }

        /// <summary>设置开机自启动启用或禁用。</summary>
        /// <param name="enabled">是否启用自启动。</param>
        /// <param name="trayExecutablePath">托盘程序可执行文件路径，可为空。</param>
        /// <returns>操作是否成功。</returns>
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
                        // executable：保存executable值。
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
            // ex：当前捕获并用于诊断的异常对象。
            catch (Exception ex)
            {
                TrayLog.Error("更新开机自启动设置失败。", ex);
                return false;
            }
        }
    }
}
