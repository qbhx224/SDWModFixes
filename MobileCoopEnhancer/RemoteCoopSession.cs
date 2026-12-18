using System.Net;
using System.Text.Json;

namespace SDWModFixes;

internal sealed record RemoteCoopSession(Guid SessionId, string Role, string RoomDisplayCode,
    IPEndPoint Endpoint, string? Transport, int? RttMs, DateTime ExpiresAtUtc)
{
    private static RemoteCoopSession? _current;
    private static long _nextRead;

    public static RemoteCoopSession? Get(bool enabled)
    {
        if (!enabled || AppContext.GetData("ReSDW.RemoteCoopSessionPath") is not string path)
            return null;
        long now = Environment.TickCount64;
        if (now >= _nextRead)
        {
            _nextRead = now + 1000;
            _current = Read(path);
        }
        return _current?.ExpiresAtUtc > DateTime.UtcNow ? _current : null;
    }

    internal static RemoteCoopSession? Read(string path)
    {
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (file.Length > 8192) return null;
            using var doc = JsonDocument.Parse(file);
            var root = doc.RootElement;
            var endpoint = root.GetProperty("endpoint");
            var expires = root.GetProperty("expiresAtUtc").GetDateTime();
            var id = root.GetProperty("sessionId").GetGuid();
            var role = root.GetProperty("role").GetString();
            var code = root.GetProperty("roomDisplayCode").GetString();
            int port = endpoint.GetProperty("port").GetInt32();
            string? transport = root.GetProperty("transport").GetString();
            var latency = root.GetProperty("rttMs");
            int? ms = latency.ValueKind == JsonValueKind.Null ? null : latency.GetInt32();
            if (root.GetProperty("schemaVersion").GetInt32() != 1 || id == Guid.Empty ||
                expires.Kind != DateTimeKind.Utc || expires <= DateTime.UtcNow ||
                root.GetProperty("mode").GetString() != "noTun" ||
                root.GetProperty("state").GetString() is not ("Connecting" or "WaitingForHost" or "PeerConnected" or "GameReady" or "Reconnecting") ||
                role is not ("host" or "guest") || code is not { Length: 6 } || !code.All(c => c is >= '0' and <= '9') ||
                transport is not (null or "p2p" or "relay") || ms < 0 ||
                endpoint.GetProperty("host").GetString() != "127.0.0.1" || port is < 1024 or > 65535)
                return null;

            return new(id, role, code, new IPEndPoint(IPAddress.Loopback, port), transport, ms, expires);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or
            KeyNotFoundException or InvalidOperationException or FormatException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }
}
