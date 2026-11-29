using System.Text.Json;
using System.Text.Json.Serialization;

namespace LiuLian.ToolBox;

public sealed record LocalApp(string Id, string Name, string Path);
public sealed record AppEntry(string Id, string Name);
public sealed record Device(string Id, string Name);
public sealed record Channel(string GuildId, string ChannelId)
{
    public string? GuildName { get; init; }
    public string? ChannelName { get; init; }
    public bool SamePlace(Channel? other) => other is not null && GuildId == other.GuildId && ChannelId == other.ChannelId;
    public bool Valid => IsSnowflake(GuildId) && IsSnowflake(ChannelId);
    internal static bool IsSnowflake(string? value) => ulong.TryParse(value,
        System.Globalization.NumberStyles.None, null, out var id) && id > 0 &&
        value == id.ToString(System.Globalization.CultureInfo.InvariantCulture);
    public Uri Link => ChannelLink("https://discord.com");
    public Uri DesktopLink => ChannelLink("discord://-");
    private Uri ChannelLink(string origin) => Valid ? new($"{origin}/channels/{GuildId}/{ChannelId}") :
        throw new InvalidOperationException();
}
public sealed record ShareSource(string Id, string Name);
public sealed record Peer(string Id, string Name, bool Online, bool SameAccount, Channel? Voice, AppEntry[] Apps);
public sealed record Alarm(string Id, DateTimeOffset Due);
public sealed record Launch(string Id, string From, string Target, string App);
public sealed record IdleSettings(bool Enabled, int Minutes, string Reply);
public sealed record MailSettings(bool Enabled, string Route, string Email = "");

internal sealed class MailboxDraft(MailSettings confirmed)
{
    private const string Domain = "@liulian.dev";
    internal MailSettings Confirmed { get; private set; } = confirmed;
    internal MailSettings Value { get; private set; } = confirmed;
    internal string Code { get; set; } = "";
    internal bool NeedsCode => !string.IsNullOrWhiteSpace(Value.Email) && !SameAddress(Value.Email, Confirmed.Email);
    internal bool CanSave => NeedsCode ? !string.IsNullOrWhiteSpace(Code) : !Value.Enabled || !string.IsNullOrWhiteSpace(Value.Email);
    internal string Address
    {
        get
        {
            var address = Value.Email.Trim();
            return address.EndsWith(Domain, StringComparison.OrdinalIgnoreCase) && !address.EndsWith(Domain, StringComparison.Ordinal)
                ? string.Concat(address.AsSpan(0, address.Length - Domain.Length), Domain) : address;
        }
    }

    internal void Edit(MailSettings value)
    {
        if (!SameAddress(Value.Email, value.Email)) Code = "";
        Value = value;
    }

    internal void Sync(MailSettings settings)
    {
        if (settings == Confirmed) return;
        Edit(new(
            Value.Enabled == Confirmed.Enabled ? settings.Enabled : Value.Enabled,
            Value.Route == Confirmed.Route ? settings.Route : Value.Route,
            SameAddress(Value.Email, Confirmed.Email) ? settings.Email : Value.Email));
        Confirmed = settings;
        if (!NeedsCode) Code = "";
    }

    internal void Commit(MailSettings settings)
    {
        Confirmed = Value = settings;
        Code = "";
    }

    private static bool SameAddress(string? first, string? second)
    {
        var a = first.AsSpan().Trim();
        var b = second.AsSpan().Trim();
        // The mail service normalizes the domain, not the local part.
        return a.SequenceEqual(b) || (a.EndsWith(Domain, StringComparison.OrdinalIgnoreCase) &&
            b.EndsWith(Domain, StringComparison.OrdinalIgnoreCase) && a[..^Domain.Length].SequenceEqual(b[..^Domain.Length]));
    }
}

public sealed record PrivateChannel(string GuildId, string ChannelId, string Name, int Limit);
public sealed record Snapshot(string Id, string Name, Channel? Voice, Peer? Peer, string Presenter,
    Device[] Devices, string DefaultDevice, IdleSettings? Idle, MailSettings? Mailbox,
    Alarm[] Alarms, Launch[] Launches)
{
    public string? OwnerId { get; init; }
}
public sealed record Credentials(string Id, string Token);
public sealed record LaunchResult(DateTimeOffset At, string Code);
public sealed record SavedAlarm(Alarm Alarm, bool Fired);

public sealed class Settings
{
    public string Appearance { get; set; } = "System";
    public string Language { get; set; } = "ZH_TW";
    public string Name { get; set; } = Environment.MachineName;
    public bool Follow { get; set; }
    public bool EndManualIdleOnInput { get; set; } = true;
    [JsonInclude, JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    internal string? AutoFollowPeerId { get; set; }
    public ShareSource? Source { get; set; }
    public bool VencordAutoShare { get; set; }
    public List<LocalApp> Apps { get; set; } = [];
    // Older clients stored the issuer of their device credential under "endpoint".
    [JsonInclude, JsonPropertyName("endpoint"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    internal string? CredentialIssuer { get; private set; }
    [JsonInclude] public string DeviceId { get; private set; } = "";
    [JsonInclude] public string ProtectedToken { get; private set; } = "";
    public Dictionary<string, LaunchResult> Results { get; set; } = [];
    public Dictionary<string, SavedAlarm> Alarms { get; set; } = [];

    public void LinkDevice(string id, string protectedToken)
    {
        CredentialIssuer = BotClient.ServiceUrl;
        DeviceId = id;
        ProtectedToken = protectedToken;
        AutoFollowPeerId = null;
        VencordAutoShare = false;
    }

    public void ForgetDevice()
    {
        CredentialIssuer = null;
        DeviceId = "";
        ProtectedToken = "";
        AutoFollowPeerId = null;
        VencordAutoShare = false;
        Results.Clear();
        Alarms.Clear();
    }
}

public sealed class SettingsStore(string path)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public Settings Load()
    {
        if (!File.Exists(path)) return new();
        var settings = JsonSerializer.Deserialize<Settings>(File.ReadAllBytes(path), Json) ?? throw new JsonException();
        if (!BotClient.IsOfficialService(settings.CredentialIssuer) &&
            (settings.CredentialIssuer is not null || settings.ProtectedToken != "" || settings.DeviceId != "" ||
             settings.AutoFollowPeerId is not null || settings.Results.Count > 0 || settings.Alarms.Count > 0))
        {
            settings.ForgetDevice();
            Save(settings);
        }
        return settings;
    }

    public void Save(Settings settings)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(file, settings, Json);
                file.Flush(true);
            }
            File.Move(temp, path, true);
        }
        finally { File.Delete(temp); }
    }
}
