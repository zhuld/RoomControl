using System;
using System.Diagnostics;
using System.IO;
using Microsoft.Win32;

namespace RoomControl.Tray
{
    /// <summary>读写当前用户注册表 <c>HKCU\Software\Microsoft\Windows\CurrentVersion\Run</c> 中的托盘自启动项。</summary>
    internal static class AutoStartManager
    {
        /// <summary>查询当前用户的开机自启动项是否存在。</summary>
        /// <returns>存在 <c>RoomControl.Tray</c> 值时返回 <c>true</c>；读取失败按未启用处理。</returns>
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

        /// <summary>启用或禁用开机自启动并写入注册表。</summary>
        /// <remarks>启用时写入带引号的程序路径并附加 <c>--autostart</c> 参数，使托盘可区分开机启动与手动启动；未指定路径时取当前进程主模块路径，路径不存在则不写入。禁用时静默删除值（值不存在也不报错）。</remarks>
        /// <param name="enabled">是否启用自启动。</param>
        /// <param name="trayExecutablePath">优先使用的托盘程序可执行文件路径，为空时取当前进程路径。</param>
        /// <returns>注册表写入成功返回 <c>true</c>；权限不足或路径无效返回 <c>false</c> 并记录日志。</returns>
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
