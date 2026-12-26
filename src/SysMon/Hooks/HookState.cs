using System.Globalization;
using System.Text.Json;

namespace SysMon.Hooks;

/// <summary>The kinds of problem a warning can be about, one per advice line of the server.</summary>
[Flags]
public enum HookTopics
{
    None = 0,
    Memory = 1,
    Io = 2,
    Disk = 4,
    Cpu = 8,
    Cgroup = 16,
}

/// <summary>What the hook remembers between runs: the last injected status and when, and the newest reported kill, when a hook last saw a non-ok status, and the topics already said at the last injected status.</summary>
public sealed record HookState(string? LastStatus, DateTimeOffset? LastInjectedAt, DateTimeOffset? LastKillAt,
    DateTimeOffset? LastNonOkAt = null, HookTopics Topics = HookTopics.None)
{
    public static HookState Empty { get; } = new(null, null, null);

    public byte[] ToJson()
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartObject();
            if (LastStatus is not null) w.WriteString("last_status", LastStatus);
            if (LastInjectedAt is { } a) w.WriteString("injected_at", a.ToString("o", CultureInfo.InvariantCulture));
            if (LastKillAt is { } k) w.WriteString("last_kill_at", k.ToString("o", CultureInfo.InvariantCulture));
            if (LastNonOkAt is { } n) w.WriteString("non_ok_at", n.ToString("o", CultureInfo.InvariantCulture));
            if (Topics != HookTopics.None) w.WriteString("topics", Topics.ToString());
            w.WriteEndObject();
        }

        return ms.ToArray();
    }

    /// <summary>A corrupt or foreign file gives <see cref="Empty"/>.</summary>
    public static HookState FromJson(ReadOnlySpan<byte> json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json.ToArray());
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return Empty;
            return new HookState(Str(doc.RootElement, "last_status"), Time(doc.RootElement, "injected_at"),
                Time(doc.RootElement, "last_kill_at"), Time(doc.RootElement, "non_ok_at"),
                Enum.TryParse<HookTopics>(Str(doc.RootElement, "topics"), out var topics) ? topics : HookTopics.None);
        }
        catch (Exception)
        {
            return Empty;
        }
    }

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;

    private static DateTimeOffset? Time(JsonElement e, string name) =>
        Str(e, name) is { } s && DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var t)
            ? t
            : null;
}
