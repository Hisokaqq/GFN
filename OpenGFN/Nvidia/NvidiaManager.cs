using System;
using System.Runtime.InteropServices;
using OpenGFN.Core;

namespace OpenGFN.Nvidia
{
    /// <summary>
    /// Configures NVIDIA GPU Driver Settings (DRS) via nvapi64.dll to force
    /// global Power Management Mode = Prefer Maximum Performance across the session.
    /// </summary>
    internal static class NvidiaManager
    {
        [DllImport("nvapi64.dll", EntryPoint = "nvapi_QueryInterface", CallingConvention = CallingConvention.Cdecl)]
        private static extern IntPtr NvAPI_QueryInterface(uint id);

        private const uint ID_NvAPI_Initialize = 0x0150E828;
        private const uint ID_NvAPI_Unload = 0xD22BDD7E;
        private const uint ID_NvAPI_DRS_CreateSession = 0x0694D52E;
        private const uint ID_NvAPI_DRS_DestroySession = 0xDAD9CFF8;
        private const uint ID_NvAPI_DRS_LoadSettings = 0x375DBD6B;
        private const uint ID_NvAPI_DRS_SaveSettings = 0xFCBC7E14;
        private const uint ID_NvAPI_DRS_RestoreAllDefaults = 0x5927B094;
        private const uint ID_NvAPI_DRS_GetBaseProfile = 0xDA8466A0;
        private const uint ID_NvAPI_DRS_SetSetting = 0x577DD202;

        private const int NVAPI_OK = 0;

        public const uint SETTING_ID_POWER_MANAGEMENT_MODE = 0x1057EB71;
        public const uint POWER_MANAGEMENT_PREFER_MAX = 0x00000001;

        public const int NVDRS_SETTING_SIZE = 12320;
        public const uint NVDRS_SETTING_VER = 0x00013020;
        public const int OFFSET_SETTING_ID = 4100;
        public const int OFFSET_SETTING_TYPE = 4104;
        public const int OFFSET_CURRENT_VALUE = 8220;
        private const uint NVDRS_DWORD_TYPE = 0;

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int Del_NvAPI_Initialize();
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int Del_NvAPI_Unload();
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int Del_NvAPI_DRS_CreateSession(out IntPtr hSession);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int Del_NvAPI_DRS_DestroySession(IntPtr hSession);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int Del_NvAPI_DRS_LoadSettings(IntPtr hSession);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int Del_NvAPI_DRS_SaveSettings(IntPtr hSession);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int Del_NvAPI_DRS_RestoreAllDefaults(IntPtr hSession);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int Del_NvAPI_DRS_GetBaseProfile(IntPtr hSession, out IntPtr hProfile);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int Del_NvAPI_DRS_SetSetting(IntPtr hSession, IntPtr hProfile, IntPtr pSetting);

        /// <summary>
        /// Allocates and populates a zeroed 12,320-byte NVDRS_SETTING_V1 struct in unmanaged memory.
        /// </summary>
        public static IntPtr AllocDwordSetting(uint settingId, uint dwordValue)
        {
            IntPtr p = Marshal.AllocHGlobal(NVDRS_SETTING_SIZE);
            Marshal.Copy(new byte[NVDRS_SETTING_SIZE], 0, p, NVDRS_SETTING_SIZE);
            Marshal.WriteInt32(p, 0, unchecked((int)NVDRS_SETTING_VER));
            Marshal.WriteInt32(p, OFFSET_SETTING_ID, unchecked((int)settingId));
            Marshal.WriteInt32(p, OFFSET_SETTING_TYPE, unchecked((int)NVDRS_DWORD_TYPE));
            Marshal.WriteInt32(p, OFFSET_CURRENT_VALUE, unchecked((int)dwordValue));
            return p;
        }

        public static void ApplyMaxPerformanceProfile()
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows) || !Settings.Current.EnableNvapiMaxPerf)
                return;

            IntPtr hSession = IntPtr.Zero;
            bool initialized = false;

            try
            {
                var init = GetDelegate<Del_NvAPI_Initialize>(ID_NvAPI_Initialize);
                if (init() != NVAPI_OK)
                    return;
                initialized = true;

                if (GetDelegate<Del_NvAPI_DRS_CreateSession>(ID_NvAPI_DRS_CreateSession)(out hSession) != NVAPI_OK)
                    return;

                if (GetDelegate<Del_NvAPI_DRS_LoadSettings>(ID_NvAPI_DRS_LoadSettings)(hSession) != NVAPI_OK)
                    return;

                GetDelegate<Del_NvAPI_DRS_RestoreAllDefaults>(ID_NvAPI_DRS_RestoreAllDefaults)(hSession);

                if (GetDelegate<Del_NvAPI_DRS_GetBaseProfile>(ID_NvAPI_DRS_GetBaseProfile)(hSession, out IntPtr hProfile) != NVAPI_OK)
                    return;

                IntPtr pSetting = AllocDwordSetting(SETTING_ID_POWER_MANAGEMENT_MODE, POWER_MANAGEMENT_PREFER_MAX);
                try
                {
                    if (GetDelegate<Del_NvAPI_DRS_SetSetting>(ID_NvAPI_DRS_SetSetting)(hSession, hProfile, pSetting) == NVAPI_OK &&
                        GetDelegate<Del_NvAPI_DRS_SaveSettings>(ID_NvAPI_DRS_SaveSettings)(hSession) == NVAPI_OK)
                    {
                        Logger.Success("NVAPI: Applied global 'Prefer Maximum Performance' GPU profile.");
                    }
                }
                finally
                {
                    Marshal.FreeHGlobal(pSetting);
                }
            }
            catch (DllNotFoundException)
            {
                Logger.Info("nvapi64.dll not present; skipping GPU profile tweak.");
            }
            catch (Exception ex)
            {
                Logger.Warn($"NVAPI configuration skipped: {ex.Message}");
            }
            finally
            {
                if (hSession != IntPtr.Zero)
                {
                    try { GetDelegate<Del_NvAPI_DRS_DestroySession>(ID_NvAPI_DRS_DestroySession)(hSession); } catch { }
                }
                if (initialized)
                {
                    try { GetDelegate<Del_NvAPI_Unload>(ID_NvAPI_Unload)(); } catch { }
                }
            }
        }

        private static T GetDelegate<T>(uint id) where T : Delegate
        {
            IntPtr ptr = NvAPI_QueryInterface(id);
            if (ptr == IntPtr.Zero)
                throw new EntryPointNotFoundException($"NVAPI 0x{id:X8} not found.");
            return Marshal.GetDelegateForFunctionPointer<T>(ptr);
        }
    }
}
