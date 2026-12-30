using System.Runtime.InteropServices;

namespace ZapretHub.Services;

public static class WinServiceHelper
{
    private const uint SC_MANAGER_CONNECT = 0x0001;
    private const uint SC_MANAGER_ENUMERATE_SERVICE = 0x0004;
    private const uint SERVICE_QUERY_STATUS = 0x0004;
    private const uint SERVICE_WIN32 = 0x00000030;
    private const uint SERVICE_ACTIVE = 0x00000001;
    private const int SC_ENUM_PROCESS_INFO = 0;
    private const uint MAX_ENUM_BYTES = 16u * 1024 * 1024;

    [StructLayout(LayoutKind.Sequential)]
    private struct SERVICE_STATUS
    {
        public uint dwServiceType;
        public uint dwCurrentState;
        public uint dwControlsAccepted;
        public uint dwWin32ExitCode;
        public uint dwServiceSpecificExitCode;
        public uint dwCheckPoint;
        public uint dwWaitHint;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ENUM_SERVICE_STATUS_PROCESS
    {
        public string lpServiceName;
        public string lpDisplayName;
        public SERVICE_STATUS_PROCESS ServiceStatusProcess;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SERVICE_STATUS_PROCESS
    {
        public uint dwServiceType;
        public uint dwCurrentState;
        public uint dwControlsAccepted;
        public uint dwWin32ExitCode;
        public uint dwServiceSpecificExitCode;
        public uint dwCheckPoint;
        public uint dwWaitHint;
        public uint dwProcessId;
        public uint dwServiceFlags;
    }

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr OpenSCManagerW(string? lpMachineName, string? lpDatabaseName, uint dwDesiredAccess);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr OpenServiceW(IntPtr hSCManager, string lpServiceName, uint dwDesiredAccess);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool QueryServiceStatus(IntPtr hService, out SERVICE_STATUS lpServiceStatus);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool EnumServicesStatusExW(
        IntPtr hSCManager,
        int InfoLevel,
        uint dwServiceType,
        uint dwServiceState,
        IntPtr lpServices,
        uint cbBufSize,
        out uint pcbBytesNeeded,
        out uint lpServicesReturned,
        ref uint lpResumeHandle,
        string? pszGroupName);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool CloseServiceHandle(IntPtr hSCObject);

    public static (bool Exists, string State) QueryState(string serviceName)
    {
        var scm = OpenSCManagerW(null, null, SC_MANAGER_CONNECT);
        if (scm == IntPtr.Zero) return (false, "Недоступно");
        try
        {
            var svc = OpenServiceW(scm, serviceName, SERVICE_QUERY_STATUS);
            if (svc == IntPtr.Zero)
            {
                var err = Marshal.GetLastWin32Error();
                return err == 5 ? (true, "Нет доступа") : (false, "Не установлена");
            }
            try
            {
                if (!QueryServiceStatus(svc, out var st)) return (true, "Unknown");
                return (true, StateToString(st.dwCurrentState));
            }
            finally { CloseServiceHandle(svc); }
        }
        finally { CloseServiceHandle(scm); }
    }

    public static bool IsRunning(string serviceName)
    {
        var (exists, state) = QueryState(serviceName);
        return exists && state == "Running";
    }

    public static List<(string Name, string DisplayName, string State)> ListRunningServices()
    {
        var list = new List<(string, string, string)>();
        var scm = OpenSCManagerW(null, null, SC_MANAGER_CONNECT | SC_MANAGER_ENUMERATE_SERVICE);
        if (scm == IntPtr.Zero) return list;
        try
        {
            uint needed = 0, returned = 0, resume = 0;
            EnumServicesStatusExW(scm, SC_ENUM_PROCESS_INFO, SERVICE_WIN32, SERVICE_ACTIVE, IntPtr.Zero, 0, out needed, out returned, ref resume, null);
            for (int attempt = 0; attempt < 2 && needed > 0 && needed <= MAX_ENUM_BYTES; attempt++)
            {
                var bufSize = needed + 4096;
                if (bufSize > MAX_ENUM_BYTES) bufSize = MAX_ENUM_BYTES;
                var buf = Marshal.AllocHGlobal((int)bufSize);
                try
                {
                    resume = 0;
                    if (EnumServicesStatusExW(scm, SC_ENUM_PROCESS_INFO, SERVICE_WIN32, SERVICE_ACTIVE, buf, bufSize, out needed, out returned, ref resume, null))
                    {
                        var structSize = Marshal.SizeOf<ENUM_SERVICE_STATUS_PROCESS>();
                        for (int i = 0; i < returned; i++)
                        {
                            var item = Marshal.PtrToStructure<ENUM_SERVICE_STATUS_PROCESS>(IntPtr.Add(buf, i * structSize));
                            list.Add((item.lpServiceName ?? "", item.lpDisplayName ?? "", StateToString(item.ServiceStatusProcess.dwCurrentState)));
                        }
                        break;
                    }
                    if (Marshal.GetLastWin32Error() != 234) break; // ERROR_MORE_DATA
                }
                finally { Marshal.FreeHGlobal(buf); }
            }
        }
        finally { CloseServiceHandle(scm); }
        return list;
    }

    private static string StateToString(uint state) => state switch
    {
        1 => "Stopped",
        2 => "StartPending",
        3 => "StopPending",
        4 => "Running",
        5 => "ContinuePending",
        6 => "PausePending",
        7 => "Paused",
        _ => "Unknown"
    };
}
