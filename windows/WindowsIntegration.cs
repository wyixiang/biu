using System.Diagnostics;
using System.ComponentModel;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace PersonalTunnel;

internal sealed class KillOnCloseJob : IDisposable
{
    readonly SafeFileHandle handle;
    public Guid Id { get; }

    public KillOnCloseJob()
    {
        Id = Guid.NewGuid();
        handle = CreateJobObject(IntPtr.Zero, Name(Id));
        var details = new JobExtendedLimits();
        details.Basic.LimitFlags = 0x2000;
        if (handle.IsInvalid || !SetInformationJobObject(handle, 9, ref details, (uint)Marshal.SizeOf<JobExtendedLimits>()))
        {
            handle.Dispose();
            throw new Win32Exception(Marshal.GetLastWin32Error());
        }
    }

    KillOnCloseJob(Guid id, SafeFileHandle handle)
    {
        Id = id;
        this.handle = handle;
    }

    public static KillOnCloseJob Open(Guid id)
    {
        const uint query = 0x0004;
        var handle = OpenJobObject(query, false, Name(id));
        if (!handle.IsInvalid) return new KillOnCloseJob(id, handle);
        int error = Marshal.GetLastWin32Error();
        handle.Dispose();
        throw new Win32Exception(error);
    }

    static string Name(Guid id) => $@"Local\PersonalTunnel.Core.{id:N}";

    public bool Contains(Process process)
    {
        if (!IsProcessInJob(process.SafeHandle, handle, out bool member))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        return member;
    }

    public void Add(Process process)
    {
        if (!AssignProcessToJobObject(handle, process.Handle)) throw new Win32Exception(Marshal.GetLastWin32Error());
    }

    public void Dispose() => handle.Dispose();

    [StructLayout(LayoutKind.Sequential)]
    struct JobBasicLimits
    {
        public long PerProcessUserTime, PerJobUserTime;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSet, MaximumWorkingSet;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass, SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct JobExtendedLimits
    {
        public JobBasicLimits Basic;
        public ulong ReadOperations, WriteOperations, OtherOperations, ReadBytes, WriteBytes, OtherBytes;
        public UIntPtr ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemory, PeakJobMemory;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern SafeFileHandle CreateJobObject(IntPtr security, string? name);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern SafeFileHandle OpenJobObject(uint access, bool inherit, string name);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool IsProcessInJob(SafeProcessHandle process, SafeFileHandle job, out bool member);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool SetInformationJobObject(SafeFileHandle job, int info, ref JobExtendedLimits value, uint length);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool AssignProcessToJobObject(SafeFileHandle job, IntPtr process);
}

internal static class WindowsProxyRoute
{
    // Windows reports Wintun adapters as IF_TYPE_PROP_VIRTUAL.
    const NetworkInterfaceType ProprietaryVirtual = (NetworkInterfaceType)53;

    public static string? UplinkBehindTunnel()
    {
        if (GetBestInterface(0, out uint routeIndex) != 0) return null;

        try
        {
            var adapters = NetworkInterface.GetAllNetworkInterfaces()
                .Where(adapter => adapter.OperationalStatus == OperationalStatus.Up &&
                    adapter.Supports(NetworkInterfaceComponent.IPv4))
                .Select(adapter => (Adapter: adapter, Properties: adapter.GetIPProperties()))
                .ToArray();
            var routed = adapters.FirstOrDefault(adapter => adapter.Properties.GetIPv4Properties()?.Index == routeIndex);
            if (routed.Adapter?.NetworkInterfaceType is not (NetworkInterfaceType.Tunnel or ProprietaryVirtual))
                return null;

            // Leave routing to Windows when there is more than one plausible uplink.
            var uplinks = adapters.Where(adapter => adapter.Adapter.NetworkInterfaceType is not
                    (NetworkInterfaceType.Tunnel or ProprietaryVirtual or NetworkInterfaceType.Loopback) &&
                adapter.Properties.GatewayAddresses.Any(gateway => gateway.Address.AddressFamily == AddressFamily.InterNetwork &&
                    !gateway.Address.Equals(IPAddress.Any)))
                .Take(2)
                .ToArray();
            return uplinks.Length == 1 ? uplinks[0].Adapter.Name : null;
        }
        catch (NetworkInformationException)
        {
            return null;
        }
    }

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    static extern uint GetBestInterface(uint destination, out uint index);
}

internal sealed class SystemProxy : IDisposable
{
    const string Key = @"Software\Microsoft\Windows\CurrentVersion\Internet Settings";
    static string Recovery => Path.Combine(CoreSession.Home, "proxy-recovery.json");
    readonly ProxyState state;
    string lastCheck = "active";
    long nextCheck;

    SystemProxy(ProxyState state) => this.state = state;

    public SystemProxy(int port)
    {
        using var key = Open();
        state = new ProxyState(key.GetValue("ProxyEnable") as int?, key.GetValue("ProxyServer") as string,
            key.GetValue("ProxyOverride") as string, $"127.0.0.1:{port}");
        File.WriteAllText(Recovery, JsonSerializer.Serialize(state));
        try
        {
            Apply(key);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public static SystemProxy Resume(int port)
    {
        var saved = ReadRecovery();
        if (saved?.Applied != $"127.0.0.1:{port}")
            throw new TunnelException("无法确认原连接的 Windows 代理设置。");
        return new SystemProxy(saved);
    }

    static ProxyState? ReadRecovery() => File.Exists(Recovery)
        ? JsonSerializer.Deserialize<ProxyState>(File.ReadAllText(Recovery)) : null;

    // Called on the controller dispatcher only while this instance owns a live proxy session.
    public string? CheckBinding(bool explicitConnect)
    {
        long now = Environment.TickCount64;
        if (!explicitConnect && now < nextCheck) return null;
        nextCheck = now + 5000;
        string trigger = explicitConnect ? "connect" : "watchdog";
        try
        {
            using var key = Open();
            string binding = Binding(key);
            // Allow other clients to finish their multi-value registry updates.
            if (binding == "missing" && (explicitConnect || lastCheck == "missing"))
            {
                binding = Binding(key);
                if (binding == "missing")
                {
                    Apply(key);
                    binding = Binding(key);
                    if (binding == "active")
                    {
                        Record("restored", trigger);
                        lastCheck = "active";
                        nextCheck = now + 30000;
                        return null;
                    }
                }
            }
            Record(binding, trigger);
            return binding switch
            {
                "active" => null,
                "other_proxy" => "当前 Windows 系统代理已指向其他代理。",
                "pac" => "当前 Windows 已配置自动代理脚本。",
                _ => "Windows 系统代理尚未恢复。"
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
            System.Security.SecurityException or TunnelException)
        {
            Record("check_failed", trigger, ex.GetType().Name);
            return "无法检查或恢复 Windows 系统代理。";
        }
    }

    string Binding(RegistryKey key)
    {
        if (!string.IsNullOrWhiteSpace(key.GetValue("AutoConfigURL") as string)) return "pac";
        string? server = key.GetValue("ProxyServer") as string;
        if (!Equals(key.GetValue("ProxyEnable"), 1) || string.IsNullOrWhiteSpace(server)) return "missing";
        return server == state.Applied ? "active" : "other_proxy";
    }

    void Apply(RegistryKey key)
    {
        key.SetValue("ProxyServer", state.Applied, RegistryValueKind.String);
        key.SetValue("ProxyOverride", "<local>", RegistryValueKind.String);
        key.SetValue("ProxyEnable", 1, RegistryValueKind.DWord);
        Notify();
    }

    void Record(string outcome, string trigger, string? errorType = null)
    {
        if (lastCheck == outcome) return;
        lastCheck = outcome;
        TunnelDiagnostics.Local.Write("system_proxy_check", new { outcome, trigger, expected = state.Applied, errorType });
    }

    public static void Recover(int? port = null)
    {
        var saved = ReadRecovery();
        if (saved is not null && (port is null || saved.Applied == $"127.0.0.1:{port}"))
            Restore(saved);
    }

    public void Dispose() => Restore(state);

    static void Restore(ProxyState saved)
    {
        using var key = Open();
        if (Equals(key.GetValue("ProxyServer"), saved.Applied))
        {
            Set(key, "ProxyEnable", saved.Enabled);
            Set(key, "ProxyOverride", saved.Override);
            Set(key, "ProxyServer", saved.Server);
            Notify();
        }
        File.Delete(Recovery);
    }

    static RegistryKey Open() => Registry.CurrentUser.OpenSubKey(Key, writable: true)
        ?? throw new TunnelException("无法打开 Windows 代理设置。");

    static void Set(RegistryKey key, string name, object? value)
    {
        if (value is null) key.DeleteValue(name, throwOnMissingValue: false);
        else key.SetValue(name, value, value is int ? RegistryValueKind.DWord : RegistryValueKind.String);
    }

    static void Notify()
    {
        InternetSetOption(IntPtr.Zero, 39, IntPtr.Zero, 0);
        InternetSetOption(IntPtr.Zero, 37, IntPtr.Zero, 0);
    }

    record ProxyState(int? Enabled, string? Server, string? Override, string Applied);

    [DllImport("wininet.dll", SetLastError = true)]
    static extern bool InternetSetOption(IntPtr internet, int option, IntPtr buffer, int length);
}

internal static class SubscriptionStorage
{
    static string PathName => Path.Combine(CoreSession.Home, "subscription.dpapi");

    public static string Load() => File.Exists(PathName)
        ? Encoding.UTF8.GetString(Protect(File.ReadAllBytes(PathName), decrypt: true)) : "";

    public static void Save(string value)
    {
        var temp = PathName + ".tmp";
        File.WriteAllBytes(temp, Protect(Encoding.UTF8.GetBytes(value), decrypt: false));
        File.Move(temp, PathName, overwrite: true);
    }

    public static void Clear() => File.Delete(PathName);

    internal static byte[] Protect(byte[] data, bool decrypt)
    {
        var pin = GCHandle.Alloc(data, GCHandleType.Pinned);
        var input = new Blob { Length = data.Length, Data = pin.AddrOfPinnedObject() };
        try
        {
            Blob output;
            bool ok = decrypt
                ? CryptUnprotectData(ref input, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 1, out output)
                : CryptProtectData(ref input, null, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 1, out output);
            if (!ok) throw new Win32Exception(Marshal.GetLastWin32Error());
            try
            {
                var bytes = new byte[output.Length];
                Marshal.Copy(output.Data, bytes, 0, bytes.Length);
                return bytes;
            }
            finally { LocalFree(output.Data); }
        }
        finally { pin.Free(); }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct Blob { public int Length; public IntPtr Data; }

    [DllImport("crypt32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool CryptProtectData(ref Blob input, string? description, IntPtr entropy, IntPtr reserved, IntPtr prompt, uint flags, out Blob output);
    [DllImport("crypt32.dll", SetLastError = true)]
    static extern bool CryptUnprotectData(ref Blob input, IntPtr description, IntPtr entropy, IntPtr reserved, IntPtr prompt, uint flags, out Blob output);
    [DllImport("kernel32.dll")]
    static extern IntPtr LocalFree(IntPtr ptr);
}
