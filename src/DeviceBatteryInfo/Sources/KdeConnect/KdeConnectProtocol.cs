using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DeviceBatteryInfo.Core;

namespace DeviceBatteryInfo.Sources.KdeConnect;

public sealed record KdeConnectPeer(string DeviceId, string Name, string Type);

internal sealed record KdeConnectPacket(string Type, JsonElement Body);

internal static class KdeConnectProtocol
{
    public const int ProtocolVersion = 8;
    public const int DefaultPort = 1716;
    public static readonly string DeviceName = DeviceNameFor(Environment.MachineName);

    public const string IdentityType = "kdeconnect.identity";
    public const string PairType = "kdeconnect.pair";
    public const string BatteryType = "kdeconnect.battery";
    public const string BatteryRequestType = "kdeconnect.battery.request";

    public const int MaxLineLength = 64 * 1024;

    // The KDE Connect apps strip these characters from a device name and cut it at 32 characters.
    private const string NameInvalidCharacters = "\"',;:.!?()[]<>";
    private const int MaxNameLength = 32;

    public static string DeviceNameFor(string computerName)
    {
        var computer = string.Concat(computerName.Where(c => !NameInvalidCharacters.Contains(c))).Trim();
        var name = computer.Length == 0 ? "Macro Deck" : $"Macro Deck - {computer}";
        return name[..Math.Min(name.Length, MaxNameLength)].TrimEnd();
    }

    public static string Identity(string deviceId, string? targetDeviceId = null)
    {
        var body = new JsonObject
        {
            ["deviceId"] = deviceId,
            ["deviceName"] = DeviceName,
            ["deviceType"] = "desktop",
            ["protocolVersion"] = ProtocolVersion,
            // Advertising only the battery keeps the phone from loading any other plugin for us.
            ["incomingCapabilities"] = new JsonArray(BatteryType),
            ["outgoingCapabilities"] = new JsonArray(BatteryRequestType),
        };
        if (targetDeviceId is not null)
        {
            body["targetDeviceId"] = targetDeviceId;
            body["targetProtocolVersion"] = ProtocolVersion;
        }

        return Line(IdentityType, body);
    }

    public static string PairRequest(long timestamp) =>
        Line(PairType, new JsonObject { ["pair"] = true, ["timestamp"] = timestamp });

    public static string BatteryRequest() =>
        Line(BatteryRequestType, new JsonObject { ["request"] = true });

    public static KdeConnectPacket? Parse(string line)
    {
        try
        {
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            if (
                root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("type", out var type)
                || type.ValueKind != JsonValueKind.String
            )
            {
                return null;
            }

            var body = root.TryGetProperty("body", out var b) && b.ValueKind == JsonValueKind.Object
                ? b.Clone()
                : JsonDocument.Parse("{}").RootElement.Clone();
            return new KdeConnectPacket(type.GetString()!, body);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static KdeConnectPeer? ParsePeer(KdeConnectPacket packet)
    {
        if (packet.Type != IdentityType || String(packet.Body, "deviceId") is not { Length: > 0 } id)
        {
            return null;
        }

        return new KdeConnectPeer(id, String(packet.Body, "deviceName") ?? id, String(packet.Body, "deviceType") ?? "");
    }

    public static bool? ParsePairAnswer(KdeConnectPacket packet) =>
        packet.Type == PairType
        && packet.Body.TryGetProperty("pair", out var pair)
        && pair.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? pair.GetBoolean()
            : null;

    // currentCharge -1 means the device has no battery.
    public static BatteryReading? ParseBattery(KdeConnectPacket packet)
    {
        if (
            packet.Type != BatteryType
            || !packet.Body.TryGetProperty("currentCharge", out var charge)
            || charge.ValueKind != JsonValueKind.Number
            || !charge.TryGetInt32(out var percent)
        )
        {
            return null;
        }

        if (percent < 0)
        {
            return BatteryReading.Unavailable;
        }

        var charging =
            packet.Body.TryGetProperty("isCharging", out var c) && c.ValueKind == JsonValueKind.True;
        var status = charging
            ? percent >= 100 ? BatteryStatus.Full : BatteryStatus.Charging
            : BatteryStatus.Discharging;
        return BatteryReading.FromPercent(percent, status);
    }

    // Must match the code the KDE Connect app shows in its pairing prompt.
    public static string VerificationKey(byte[] ownPublicKey, byte[] peerPublicKey, long timestamp)
    {
        var (first, second) =
            ownPublicKey.AsSpan().SequenceCompareTo(peerPublicKey) > 0
                ? (ownPublicKey, peerPublicKey)
                : (peerPublicKey, ownPublicKey);
        var stamp = Encoding.ASCII.GetBytes(timestamp.ToString(System.Globalization.CultureInfo.InvariantCulture));
        var hash = SHA256.HashData([.. first, .. second, .. stamp]);
        return Convert.ToHexString(hash, 0, 4);
    }

    private static string? String(JsonElement body, string name) =>
        body.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static string Line(string type, JsonObject body) =>
        new JsonObject
        {
            ["id"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            ["type"] = type,
            ["body"] = body,
        }.ToJsonString() + "\n";
}
