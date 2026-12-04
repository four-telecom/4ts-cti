using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Vodia.Cti.Tray;

internal sealed class CallRecord
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public DateTime Start { get; set; }
    public string Direction { get; set; } = "IN";
    public string Number { get; set; } = "";
    public string? Name { get; set; }
    public bool Answered { get; set; }
    public DateTime? ConnectedAt { get; set; }
    public TimeSpan? Duration { get; set; }
    /// <summary>True while the call is in progress (not persisted as such after a restart).</summary>
    public bool Active { get; set; }
    public string? Note { get; set; }
    public DateTime? NoteChanged { get; set; }

    public bool Missed => Direction == "IN" && !Answered && !Active;
}

/// <summary>
/// Per-user call history with notes. Stored encrypted with DPAPI (current user) in
/// %APPDATA%\VodiaCti\calls.dat – notes may contain customer information.
/// </summary>
internal sealed class CallHistory
{
    private const int MaxEntries = 2000;
    private static readonly byte[] Entropy = "Vodia.Cti.CallHistory.v1"u8.ToArray();
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = false };
    private static string FilePath => Path.Combine(UserSettings.Directory, "calls.dat");

    public List<CallRecord> Items { get; private set; } = [];

    /// <summary>Raised on the UI thread after any change (new call, state change, note).</summary>
    public event Action<CallRecord?>? Changed;

    public static CallHistory Load(UserSettings legacy)
    {
        var h = new CallHistory();
        try
        {
            if (File.Exists(FilePath))
            {
                var plain = ProtectedData.Unprotect(File.ReadAllBytes(FilePath), Entropy, DataProtectionScope.CurrentUser);
                h.Items = JsonSerializer.Deserialize<List<CallRecord>>(plain, Json) ?? [];
            }
        }
        catch (Exception ex) when (ex is IOException or CryptographicException or JsonException or UnauthorizedAccessException)
        {
            // Unreadable history (e.g. profile restored on another machine): keep a backup, start fresh.
            try { File.Copy(FilePath, FilePath + ".unreadable", overwrite: true); } catch (IOException) { }
            h.Items = [];
        }
        foreach (var r in h.Items) r.Active = false; // calls cannot survive a restart of the app
        // One-time migration of the plain-text history of 0.2.0 (tray.json "Recent").
        if (legacy.Recent.Count > 0)
        {
            foreach (var old in legacy.Recent)
                h.Items.Add(new CallRecord { Start = old.Time, Direction = old.Direction, Number = old.Number, Name = old.Name, Answered = old.Answered, Duration = old.Duration });
            legacy.Recent.Clear();
            legacy.Save();
            h.Save();
        }
        return h;
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(UserSettings.Directory);
            if (Items.Count > MaxEntries) Items = Items.OrderBy(i => i.Start).Skip(Items.Count - MaxEntries).ToList();
            var cipher = ProtectedData.Protect(JsonSerializer.SerializeToUtf8Bytes(Items, Json), Entropy, DataProtectionScope.CurrentUser);
            var tmp = FilePath + ".tmp";
            File.WriteAllBytes(tmp, cipher);
            File.Move(tmp, FilePath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException)
        {
            System.Diagnostics.Debug.WriteLine("call history not saved: " + ex.Message);
        }
    }

    public void Add(CallRecord r)
    {
        Items.Add(r);
        Save();
        Changed?.Invoke(r);
    }

    public void Update(CallRecord r, bool persist = true)
    {
        if (persist) Save();
        Changed?.Invoke(r);
    }

    public void Remove(CallRecord r)
    {
        Items.Remove(r);
        Save();
        Changed?.Invoke(null);
    }

    public void SetNote(CallRecord r, string? note)
    {
        var n = string.IsNullOrWhiteSpace(note) ? null : note.Trim();
        if (n == r.Note) return;
        r.Note = n;
        r.NoteChanged = DateTime.Now;
        Update(r);
    }

    /// <summary>CSV (semicolon, UTF-8 with BOM for Excel) of the given records including notes.</summary>
    public static string ToCsv(IEnumerable<CallRecord> records)
    {
        // Cells starting with = + - @ (or tab/CR) would be evaluated as formulas by spreadsheets; caller names
        // and numbers are caller-controlled, so such cells get a leading apostrophe (OWASP CSV injection).
        static string Q(string? s)
        {
            s ??= "";
            if (s.Length > 0 && s[0] is '=' or '+' or '-' or '@' or '\t' or '\r' && !(s[0] == '+' && s.Skip(1).All(c => char.IsAsciiDigit(c) || c is ' ' or '*' or '#')))
                s = "'" + s;
            return "\"" + s.Replace("\"", "\"\"") + "\"";
        }
        var sb = new StringBuilder();
        sb.AppendLine(UiText.T("Datum;Uhrzeit;Richtung;Nummer;Name;Angenommen;Dauer;Notiz", "Date;Time;Direction;Number;Name;Answered;Duration;Note"));
        foreach (var r in records.OrderByDescending(r => r.Start))
        {
            var dir = r.Direction == "IN" ? UiText.T("eingehend", "incoming") : UiText.T("ausgehend", "outgoing");
            sb.AppendLine(string.Join(";", Q(r.Start.ToString("d")), Q(r.Start.ToString("T")), Q(dir), Q(r.Number), Q(r.Name),
                Q(r.Answered ? UiText.T("ja", "yes") : UiText.T("nein", "no")), Q(AgentConnection.FormatDuration(r.Duration)), Q(r.Note)));
        }
        return sb.ToString();
    }
}
