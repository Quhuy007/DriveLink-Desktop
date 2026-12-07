using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
namespace DriveLink.Services.Lan;

/// <summary>Loại mạng theo Windows: điểm phát sóng của chính máy này, mạng riêng, mạng miền (công ty) hoặc mạng công cộng.</summary>
public enum LanNetworkKind { Hotspot, Private, Domain, Public }

/// <summary>Một địa chỉ IPv4 của máy này trên một mạng, kèm loại mạng và tên (tên Wi-Fi hoặc tên mạng Windows đặt).</summary>
public sealed record LanEndpoint(IPAddress Address, int PrefixLength, LanNetworkKind Kind, string Name)
{
    /// <summary>Chỉ chia sẻ với điện thoại trên điểm phát sóng của máy và trên mạng riêng/miền; mạng công cộng thì không.</summary>
    public bool Allowed => Kind != LanNetworkKind.Public;
    public string KindLabel => Kind switch { LanNetworkKind.Hotspot => "điểm phát sóng", LanNetworkKind.Private => "mạng riêng", LanNetworkKind.Domain => "mạng công ty", _ => "mạng công cộng" };
    public string Label => Kind == LanNetworkKind.Hotspot ? $"Điểm phát sóng của máy này · {Address}" : $"“{Name}” ({KindLabel}) · {Address}";
    /// <summary>Dải địa chỉ của mạng, ví dụ 192.168.137.0/24.</summary>
    public string Subnet => $"{Network(Address, PrefixLength)}/{PrefixLength}";
    public bool Contains(IPAddress remote) =>
        remote.AddressFamily == AddressFamily.InterNetwork && Network(remote, PrefixLength).Equals(Network(Address, PrefixLength));
    public override string ToString() => Label;

    private static IPAddress Network(IPAddress address, int prefix)
    {
        var bytes = address.MapToIPv4().GetAddressBytes();
        for (var i = 0; i < 4; i++)
        {
            var bits = Math.Clamp(prefix - i * 8, 0, 8);
            bytes[i] &= (byte)(0xFF << (8 - bits));
        }
        return new IPAddress(bytes);
    }
}

/// <summary>Một địa chỉ IPv4 của một card mạng đang hoạt động, trước khi phân loại.</summary>
public sealed record NetworkCandidate(string Description, IPAddress Address, int PrefixLength, LanNetworkKind? Category, string? NetworkName);

/// <summary>
/// Nhận diện các mạng máy đang nối: tên Wi-Fi và loại mạng lấy từ Network List Manager của Windows (không cần quyền quản trị),
/// điểm phát sóng di động nhận ra qua card "Wi-Fi Direct Virtual Adapter". Card ảo (Hyper-V, WSL, VPN…) không có hồ sơ mạng nên bị bỏ qua.
/// Không đọc được loại mạng thì coi như mạng công cộng (an toàn hơn).
/// </summary>
public static class LanNetworks
{
    public static IReadOnlyList<LanEndpoint> Detect()
    {
        Dictionary<Guid, (LanNetworkKind Kind, string Name)> profiles;
        try { profiles = Profiles(); } catch (Exception ex) when (ex is COMException or InvalidCastException or InvalidComObjectException or NotSupportedException) { profiles = []; }
        var candidates = new List<NetworkCandidate>();
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces().Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType is not NetworkInterfaceType.Loopback and not NetworkInterfaceType.Tunnel))
        {
            var profile = Guid.TryParse(nic.Id, out var id) && profiles.TryGetValue(id, out var p) ? p : ((LanNetworkKind, string)?)null;
            foreach (var unicast in nic.GetIPProperties().UnicastAddresses.Where(u => u.Address.AddressFamily == AddressFamily.InterNetwork))
                candidates.Add(new(nic.Description, unicast.Address, unicast.PrefixLength, profile?.Item1, profile?.Item2));
        }
        return Classify(candidates);
    }

    /// <summary>Phân loại (thuần, để kiểm thử): điểm phát sóng trước, rồi mạng riêng/công ty, mạng công cộng cuối.</summary>
    public static IReadOnlyList<LanEndpoint> Classify(IEnumerable<NetworkCandidate> candidates)
    {
        var result = new List<LanEndpoint>();
        foreach (var c in candidates)
        {
            var bytes = c.Address.GetAddressBytes();
            if (IPAddress.IsLoopback(c.Address) || bytes[0] == 169 && bytes[1] == 254) continue;
            if (c.Category is null && c.Description.Contains("Wi-Fi Direct Virtual Adapter", StringComparison.OrdinalIgnoreCase))
                result.Add(new(c.Address, c.PrefixLength, LanNetworkKind.Hotspot, "Điểm phát sóng"));
            else if (c.Category is { } kind)
                result.Add(new(c.Address, c.PrefixLength, kind, string.IsNullOrWhiteSpace(c.NetworkName) ? "Mạng" : c.NetworkName.Trim()));
        }
        return result.OrderBy(e => e.Kind switch { LanNetworkKind.Hotspot => 0, LanNetworkKind.Private or LanNetworkKind.Domain => 1, _ => 2 }).ThenBy(e => e.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    /// <summary>Địa chỉ của máy gửi yêu cầu có thuộc một mạng được phép không.</summary>
    public static bool IsAllowed(IPAddress remote, IEnumerable<LanEndpoint> endpoints)
    {
        if (remote.IsIPv4MappedToIPv6) remote = remote.MapToIPv4();
        return endpoints.Any(e => e.Allowed && e.Contains(remote));
    }

    // ---------- Network List Manager (COM, có sẵn trong Windows) ----------
    private static Dictionary<Guid, (LanNetworkKind, string)> Profiles()
    {
        var result = new Dictionary<Guid, (LanNetworkKind, string)>();
        var type = Type.GetTypeFromCLSID(new Guid("DCB00C01-570F-4A9B-8D69-199FDBA5723B"), throwOnError: true)!;
        var manager = (INetworkListManager)Activator.CreateInstance(type)!;
        try
        {
            var connections = manager.GetNetworkConnections();
            while (connections.Next(1, out var connection, out var fetched) == 0 && fetched == 1)
            {
                try
                {
                    var network = connection.GetNetwork();
                    var kind = network.GetCategory() switch { 1 => LanNetworkKind.Private, 2 => LanNetworkKind.Domain, _ => LanNetworkKind.Public };
                    result[connection.GetAdapterId()] = (kind, network.GetName());
                    Marshal.ReleaseComObject(network);
                }
                finally { Marshal.ReleaseComObject(connection); }
            }
            Marshal.ReleaseComObject(connections);
        }
        finally { Marshal.ReleaseComObject(manager); }
        return result;
    }

    [ComImport, Guid("DCB00000-570F-4A9B-8D69-199FDBA5723B"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
    private interface INetworkListManager
    {
        object GetNetworks(int flags);
        object GetNetwork(Guid networkId);
        IEnumNetworkConnections GetNetworkConnections();
    }

    [ComImport, Guid("DCB00006-570F-4A9B-8D69-199FDBA5723B"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
    private interface IEnumNetworkConnections
    {
        [DispId(-4)] object GetNewEnum();
        [PreserveSig] int Next(uint count, [MarshalAs(UnmanagedType.Interface)] out INetworkConnection connection, out uint fetched);
    }

    [ComImport, Guid("DCB00005-570F-4A9B-8D69-199FDBA5723B"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
    private interface INetworkConnection
    {
        INetwork GetNetwork();
        bool IsConnectedToInternet();
        bool IsConnected();
        int GetConnectivity();
        Guid GetConnectionId();
        Guid GetAdapterId();
    }

    [ComImport, Guid("DCB00002-570F-4A9B-8D69-199FDBA5723B"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
    private interface INetwork
    {
        [return: MarshalAs(UnmanagedType.BStr)] string GetName();
        void SetName([MarshalAs(UnmanagedType.BStr)] string name);
        [return: MarshalAs(UnmanagedType.BStr)] string GetDescription();
        void SetDescription([MarshalAs(UnmanagedType.BStr)] string description);
        Guid GetNetworkId();
        int GetDomainType();
        object GetNetworkConnections();
        void GetTimeCreatedAndConnected(out uint createdLow, out uint createdHigh, out uint connectedLow, out uint connectedHigh);
        bool IsConnectedToInternet();
        bool IsConnected();
        int GetConnectivity();
        int GetCategory();
    }
}

/// <summary>
/// Mở tường lửa Windows cho đúng một việc: điện thoại trong điểm phát sóng của máy này vào cổng chia sẻ của DriveLink.
/// Windows coi điểm phát sóng là mạng công cộng và quy tắc "Chặn" luôn thắng "Cho phép", nên cần: bỏ quy tắc chặn của
/// chính tệp DriveLink này rồi thêm quy tắc cho phép giới hạn theo dải địa chỉ điểm phát sóng và cổng. Mạng công cộng khác vẫn bị chặn
/// (mặc định của Windows). Chạy PowerShell bằng quyền quản trị: người dùng xác nhận trong hộp UAC.
/// </summary>
public static class LanFirewall
{
    public const string RuleName = "DriveLink - chia sẻ với điện thoại qua điểm phát sóng";

    public static string Script(string program, string subnet, int port)
    {
        if (!System.Text.RegularExpressions.Regex.IsMatch(subnet, @"^\d{1,3}(\.\d{1,3}){3}/\d{1,2}$")) throw new ArgumentException("Dải địa chỉ không hợp lệ.", nameof(subnet));
        var path = program.Replace("'", "''");
        return $"$ErrorActionPreference='Stop'; $p='{path}'; " +
               "Get-NetFirewallApplicationFilter | Where-Object { $_.Program -eq $p } | Get-NetFirewallRule | Where-Object { $_.Action -eq 'Block' -and $_.Direction -eq 'Inbound' } | Remove-NetFirewallRule; " +
               $"Get-NetFirewallRule -DisplayName '{RuleName}' -ErrorAction SilentlyContinue | Remove-NetFirewallRule; " +
               $"New-NetFirewallRule -DisplayName '{RuleName}' -Direction Inbound -Action Allow -Protocol TCP -LocalPort {port} -RemoteAddress {subnet} -Profile Any -Program $p | Out-Null";
    }

    /// <summary>Chạy kịch bản bằng quyền quản trị. Trả về null nếu xong, hoặc thông báo lỗi (kể cả khi người dùng bấm Không ở hộp UAC).</summary>
    public static async Task<string?> AllowHotspotAsync(string program, string subnet, int port)
    {
        var encoded = Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(Script(program, subnet, port)));
        var start = new System.Diagnostics.ProcessStartInfo("powershell.exe", $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand {encoded}")
        { UseShellExecute = true, Verb = "runas", WindowStyle = System.Diagnostics.ProcessWindowStyle.Hidden };
        try
        {
            using var process = System.Diagnostics.Process.Start(start);
            if (process is null) return "Không chạy được PowerShell.";
            await process.WaitForExitAsync();
            if (process.ExitCode != 0) return "Windows không tạo được quy tắc tường lửa (mã " + process.ExitCode + ").";
            SecurityLog.Write("firewall-hotspot", $"Cho phép điện thoại trong điểm phát sóng {subnet} vào cổng {port}");
            return null;
        }
        catch (System.ComponentModel.Win32Exception) { return "Chưa đổi tường lửa (đã bấm Không ở hộp hỏi quyền quản trị)."; }
    }
}
