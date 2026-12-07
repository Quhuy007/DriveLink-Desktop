using System.Text;
using Windows.Networking.Connectivity;
using Windows.Networking.NetworkOperators;
namespace DriveLink.Services.Lan;

/// <summary>Trạng thái điểm phát sóng di động của Windows.</summary>
public sealed record HotspotStatus(bool Available, bool On, string Ssid, string Passphrase, int Clients, IReadOnlyList<string> ClientNames, string Reason)
{
    public static HotspotStatus Unavailable(string reason) => new(false, false, "", "", 0, [], reason);
}

/// <summary>Điều khiển điểm phát sóng (thật: <see cref="WindowsHotspot"/>; kiểm thử: bản giả).</summary>
public interface IHotspotControl
{
    HotspotStatus Status();
    Task<string?> StartAsync();
    Task StopAsync();
}

/// <summary>
/// Điểm phát sóng di động của Windows qua API có sẵn (NetworkOperatorTetheringManager), không cần quyền quản trị:
/// đọc tên/mật khẩu Wi-Fi, số thiết bị đang nối, bật/tắt. Windows chỉ bật được khi máy đang có một kết nối mạng để chia sẻ.
/// </summary>
public sealed class WindowsHotspot : IHotspotControl
{
    private static NetworkOperatorTetheringManager? Manager(out string reason)
    {
        reason = "";
        var profile = NetworkInformation.GetInternetConnectionProfile();
        if (profile is null) { reason = "Windows chỉ bật được điểm phát sóng khi máy tính đang nối một mạng (Wi-Fi hoặc cáp) để chia sẻ."; return null; }
        var capability = NetworkOperatorTetheringManager.GetTetheringCapabilityFromConnectionProfile(profile);
        if (capability != TetheringCapability.Enabled)
        {
            reason = capability switch
            {
                TetheringCapability.DisabledByGroupPolicy => "Điểm phát sóng bị tắt bởi chính sách của máy (Group Policy).",
                TetheringCapability.DisabledByHardwareLimitation or TetheringCapability.DisabledDueToUnknownCause => "Card Wi-Fi của máy này không phát được điểm phát sóng.",
                TetheringCapability.DisabledBySku or TetheringCapability.DisabledByOperator or TetheringCapability.DisabledBySystemCapability => "Kết nối mạng hiện tại không cho chia sẻ làm điểm phát sóng.",
                _ => "Không dùng được điểm phát sóng (" + capability + ").",
            };
            return null;
        }
        return NetworkOperatorTetheringManager.CreateFromConnectionProfile(profile);
    }

    public HotspotStatus Status()
    {
        try
        {
            var manager = Manager(out var reason);
            if (manager is null) return HotspotStatus.Unavailable(reason);
            var on = manager.TetheringOperationalState == TetheringOperationalState.On;
            var config = manager.GetCurrentAccessPointConfiguration();
            var names = new List<string>();
            if (on)
                foreach (var client in manager.GetTetheringClients())
                    names.Add(client.HostNames.Select(h => h.DisplayName).FirstOrDefault(n => !n.Contains(':') && !char.IsDigit(n[0])) ?? client.MacAddress);
            return new(true, on, config.Ssid, config.Passphrase, on ? (int)manager.ClientCount : 0, names, "");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { return HotspotStatus.Unavailable("Không đọc được trạng thái điểm phát sóng: " + ex.Message.Trim()); }
    }

    public async Task<string?> StartAsync()
    {
        try
        {
            var manager = Manager(out var reason);
            if (manager is null) return reason;
            if (manager.TetheringOperationalState == TetheringOperationalState.On) return null;
            var result = await manager.StartTetheringAsync();
            return result.Status == TetheringOperationStatus.Success ? null
                : "Windows không bật được điểm phát sóng (" + result.Status + (string.IsNullOrWhiteSpace(result.AdditionalErrorMessage) ? "" : ": " + result.AdditionalErrorMessage.Trim()) + ").";
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { return "Không bật được điểm phát sóng: " + ex.Message.Trim(); }
    }

    public async Task StopAsync()
    {
        try
        {
            var manager = Manager(out _);
            if (manager?.TetheringOperationalState == TetheringOperationalState.On) await manager.StopTetheringAsync();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { }
    }
}

/// <summary>
/// Điểm phát sóng dùng cho "Chia sẻ với điện thoại": nhớ DriveLink có phải là bên bật nó không,
/// để chỉ tự tắt điểm phát sóng mà chính DriveLink đã bật (khi tắt chia sẻ, hết giờ không dùng, hoặc thoát app).
/// </summary>
public sealed class HotspotSession(IHotspotControl control)
{
    public bool StartedByDriveLink { get; private set; }
    public HotspotStatus Status() => control.Status();

    public async Task<string?> StartAsync()
    {
        var before = control.Status();
        if (before.On) return null; // Người dùng đã tự bật: không đánh dấu là của DriveLink.
        var error = await control.StartAsync();
        if (error is null) { StartedByDriveLink = true; SecurityLog.Write("hotspot-on", "DriveLink bật điểm phát sóng để chia sẻ với điện thoại"); }
        return error;
    }

    /// <summary>Tắt nếu (và chỉ nếu) DriveLink đã bật. <paramref name="reason"/> ghi vào nhật ký.</summary>
    public async Task<bool> StopIfOursAsync(string reason)
    {
        if (!StartedByDriveLink) return false;
        StartedByDriveLink = false;
        await control.StopAsync();
        SecurityLog.Write("hotspot-off", "DriveLink tắt điểm phát sóng: " + reason);
        return true;
    }

    /// <summary>
    /// Nội dung mã QR để điện thoại tự nối Wi-Fi (chuẩn "WIFI:" mà camera iPhone và Android đều đọc được).
    /// Ký tự đặc biệt trong tên và mật khẩu được thoát bằng dấu \.
    /// </summary>
    public static string WifiQr(string ssid, string passphrase)
    {
        static string Escape(string value)
        {
            var sb = new StringBuilder();
            foreach (var c in value) { if (c is '\\' or ';' or ',' or ':' or '"') sb.Append('\\'); sb.Append(c); }
            return sb.ToString();
        }
        return passphrase.Length == 0 ? $"WIFI:T:nopass;S:{Escape(ssid)};;" : $"WIFI:T:WPA;S:{Escape(ssid)};P:{Escape(passphrase)};;";
    }
}
