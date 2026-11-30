using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows.Automation;
using Microsoft.Win32;

namespace CloudyaCallBridge;

/// <summary>
/// Liest das Anruf-Popup des NFON-Desktop-Clients „Cloudya“ per UI Automation aus
/// und meldet eingehende Anrufe an den Vertragsverwaltung-Webhook api/telephony/incoming.
/// </summary>
public sealed class Config
{
    public string HelpdeskUrl { get; set; } = "";
    public string Token { get; set; } = "";
    public string Extension { get; set; } = "";
    /// <summary>none | ticket (Ticket/Firma öffnen, falls zugeordnet) | always (sonst Anrufliste)</summary>
    public string OpenInBrowser { get; set; } = "ticket";
    public int PollIntervalMs { get; set; } = 500;

    public static string FilePath => Path.Combine(AppContext.BaseDirectory, "appsettings.json");

    public static Config Load()
    {
        Config c;
        try { c = JsonSerializer.Deserialize<Config>(File.ReadAllText(FilePath)) ?? new(); }
        catch { return new(); }
        c.Normalize();
        return c;
    }

    /// <summary>
    /// Erlaubt, die komplette Webhook-URL aus den Vertragsverwaltung-Einstellungen in „Token“ (oder „HelpdeskUrl“)
    /// einzufügen: Token und Basis-URL werden daraus gelesen.
    /// </summary>
    void Normalize()
    {
        foreach (var raw in new[] { Token, HelpdeskUrl })
        {
            var m = Regex.Match(raw ?? "", @"^(?<base>https?://.+?/)api/telephony/incoming\?(?<q>.*)$", RegexOptions.IgnoreCase);
            if (!m.Success) continue;
            var tok = Regex.Match(m.Groups["q"].Value, @"(?:^|&)token=(?<t>[^&]+)");
            if (tok.Success) Token = Uri.UnescapeDataString(tok.Groups["t"].Value);
            if (string.IsNullOrWhiteSpace(HelpdeskUrl) || HelpdeskUrl.Contains("example.local") || HelpdeskUrl == raw)
                HelpdeskUrl = m.Groups["base"].Value;
            break;
        }
        Token = Token?.Trim() ?? "";
        HelpdeskUrl = HelpdeskUrl?.Trim() ?? "";
    }

    public bool IsValid => Uri.TryCreate(HelpdeskUrl, UriKind.Absolute, out _) && !string.IsNullOrWhiteSpace(Token);
}

public record WebhookResult(int Id, int? CompanyId, int? ContactId, int? TicketId, int? SuggestionId);

/// <summary>Erkennt das Cloudya-Anruf-Popup (kleines Top-Level-Fenster mit Titel „Cloudya“).</summary>
public sealed class CloudyaWatcher
{
    static readonly Regex Number = new(@"^\+?[0-9][0-9 ()/\-]{4,}$", RegexOptions.Compiled);
    readonly HashSet<string> active = new();

    /// <summary>Liefert die Rufnummern neu aufgetauchter Popups (Name, Nummer).</summary>
    public List<(string? Name, string Number)> Poll()
    {
        var found = new List<(string?, string)>();
        var current = new HashSet<string>();
        var pids = Process.GetProcessesByName("Cloudya").Select(p => p.Id).ToHashSet();
        if (pids.Count == 0) { active.Clear(); return found; }

        var windows = AutomationElement.RootElement.FindAll(TreeScope.Children, Condition.TrueCondition);
        foreach (AutomationElement w in windows)
        {
            try
            {
                var c = w.Current;
                if (!pids.Contains(c.ProcessId) || c.Name != "Cloudya") continue;
                if (c.BoundingRectangle.IsEmpty || c.BoundingRectangle.Width > 700) continue; // Hauptfenster ausschließen

                var texts = w.FindAll(TreeScope.Descendants, Condition.TrueCondition)
                    .Cast<AutomationElement>()
                    .Select(e => e.Current.Name?.Trim())
                    .Where(t => !string.IsNullOrEmpty(t))
                    .Distinct()
                    .ToList();
                var idx = texts.FindIndex(t => Number.IsMatch(t!));
                if (idx < 0) continue;

                var number = texts[idx]!;
                var key = $"{c.NativeWindowHandle}|{number}";
                current.Add(key);
                if (active.Contains(key)) continue;

                // Name steht im Popup direkt vor der Nummer (davor nur Initialen)
                var name = idx > 0 && texts[idx - 1] != "Cloudya" && texts[idx - 1]!.Length > 3 ? texts[idx - 1] : null;
                found.Add((name, number));
            }
            catch (ElementNotAvailableException) { }
        }
        active.Clear();
        active.UnionWith(current);
        return found;
    }
}

public sealed class TrayApp : ApplicationContext
{
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string AppName = "CloudyaCallBridge";

    readonly NotifyIcon tray;
    readonly ToolStripMenuItem lastItem = new("Noch kein Anruf") { Enabled = false };
    readonly ToolStripMenuItem autostartItem = new("Mit Windows starten");
    readonly CloudyaWatcher watcher = new();
    readonly HttpClient http = new() { Timeout = TimeSpan.FromSeconds(15) };
    readonly CancellationTokenSource cts = new();
    Config cfg = Config.Load();

    public TrayApp()
    {
        autostartItem.Checked = IsAutostart();
        autostartItem.Click += (_, _) => ToggleAutostart();
        var menu = new ContextMenuStrip();
        menu.Items.Add(lastItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Test-Anruf senden…", null, (_, _) => TestCall());
        menu.Items.Add("Einstellungen bearbeiten", null, (_, _) => Process.Start("notepad.exe", $"\"{Config.FilePath}\""));
        menu.Items.Add("Einstellungen neu laden", null, (_, _) => { cfg = Config.Load(); Balloon("Einstellungen geladen", cfg.IsValid ? cfg.HelpdeskUrl : "Unvollständig: HelpdeskUrl/Token fehlen"); });
        menu.Items.Add("Logdatei öffnen", null, (_, _) => { if (File.Exists(Log.FilePath)) Process.Start("notepad.exe", $"\"{Log.FilePath}\""); });
        menu.Items.Add(autostartItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Beenden", null, (_, _) => ExitThread());

        tray = new NotifyIcon { Icon = SystemIcons.Information, Text = "Cloudya → Vertragsverwaltung", ContextMenuStrip = menu, Visible = true };
        if (!cfg.IsValid) Balloon("Einrichtung nötig", "Bitte HelpdeskUrl und Token in den Einstellungen eintragen.");
        Log.Write("Gestartet");

        var thread = new Thread(WatchLoop) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.MTA);
        thread.Start();
    }

    void WatchLoop()
    {
        while (!cts.IsCancellationRequested)
        {
            try
            {
                foreach (var (name, number) in watcher.Poll())
                    _ = ReportAsync(name, number);
            }
            catch (System.Runtime.InteropServices.COMException) { /* UI-Automation kurzzeitig nicht verfügbar – nächster Durchlauf */ }
            catch (Exception ex) { Log.Write("Fehler beim Auslesen: " + ex.Message); }
            Thread.Sleep(Math.Max(200, cfg.PollIntervalMs));
        }
    }

    async Task ReportAsync(string? name, string number)
    {
        Log.Write($"Anruf erkannt: {number} {name}");
        SetLast($"{DateTime.Now:HH:mm} {name ?? number}");
        if (!cfg.IsValid) { Log.Write("Nicht gemeldet: Einstellungen unvollständig"); return; }
        try
        {
            var baseUrl = cfg.HelpdeskUrl.TrimEnd('/') + "/";
            var url = $"{baseUrl}api/telephony/incoming?token={Uri.EscapeDataString(cfg.Token)}&caller={Uri.EscapeDataString(number)}";
            if (!string.IsNullOrWhiteSpace(cfg.Extension)) url += $"&extension={Uri.EscapeDataString(cfg.Extension)}";
            using var resp = await http.PostAsync(url, null);
            if (!resp.IsSuccessStatusCode)
            {
                var hint = (int)resp.StatusCode switch
                {
                    401 => "Token falsch – bitte mit Einstellungen → Telefonie vergleichen",
                    400 => "Anfrage ungültig – Token/URL prüfen",
                    404 => "Webhook nicht gefunden – HelpdeskUrl prüfen",
                    _ => $"HTTP {(int)resp.StatusCode}"
                };
                var body = await resp.Content.ReadAsStringAsync();
                Log.Write($"Webhook-Fehler {(int)resp.StatusCode}: {hint}");
                Log.Write($"  URL: {url.Replace(Uri.EscapeDataString(cfg.Token), $"<token:{cfg.Token.Length} Zeichen>")}");
                Log.Write($"  Antwort: {body[..Math.Min(500, body.Length)].ReplaceLineEndings(" ")}");
                Balloon("Anruf nicht gemeldet", $"{number}: {hint}");
                return;
            }
            var r = await resp.Content.ReadFromJsonAsync<WebhookResult>(new JsonSerializerOptions(JsonSerializerDefaults.Web));
            Log.Write($"Gemeldet: Log {r?.Id}, Firma {r?.CompanyId}, Ticket {r?.TicketId}, Vorschlag {r?.SuggestionId}");

            string? target = r?.TicketId is int t ? $"tickets/{t}"
                           : r?.SuggestionId is int sg ? $"suggestions?s={sg}"
                           : r?.CompanyId is int c ? $"companies/{c}"
                           : cfg.OpenInBrowser == "always" ? "calls" : null;
            if (target != null && cfg.OpenInBrowser is "ticket" or "always" && !await OpenInExistingWindowAsync(baseUrl, target))
                Process.Start(new ProcessStartInfo(baseUrl + target) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Log.Write("Webhook nicht erreichbar: " + ex.Message);
            Balloon("Anruf nicht gemeldet", $"{number}: {ex.Message}");
        }
    }

    /// <summary>Bittet ein bereits offenes HelpDesk-Fenster, zur Seite zu wechseln. false = keins offen (oder ältere Server-Version).</summary>
    async Task<bool> OpenInExistingWindowAsync(string baseUrl, string target)
    {
        try
        {
            var url = $"{baseUrl}api/telephony/open?token={Uri.EscapeDataString(cfg.Token)}&target={Uri.EscapeDataString(target)}";
            if (!string.IsNullOrWhiteSpace(cfg.Extension)) url += $"&extension={Uri.EscapeDataString(cfg.Extension)}";
            using var resp = await http.PostAsync(url, null);
            if (!resp.IsSuccessStatusCode) return false;
            var r = await resp.Content.ReadFromJsonAsync<OpenResult>(new JsonSerializerOptions(JsonSerializerDefaults.Web));
            if (r?.Opened == true) Log.Write($"Im offenen Fenster angezeigt: {target}");
            return r?.Opened == true;
        }
        catch (Exception ex) { Log.Write("Offenes Fenster nicht erreichbar: " + ex.Message); return false; }
    }

    record OpenResult(bool Opened);

    void TestCall()
    {
        var number = Microsoft.VisualBasic.Interaction.InputBox("Rufnummer für den Test-Anruf:", "Test-Anruf", "");
        if (!string.IsNullOrWhiteSpace(number)) _ = ReportAsync("Test", number.Trim());
    }

    void SetLast(string text)
    {
        if (tray.ContextMenuStrip!.InvokeRequired) tray.ContextMenuStrip.BeginInvoke(() => lastItem.Text = "Letzter Anruf: " + text);
        else lastItem.Text = "Letzter Anruf: " + text;
    }

    void Balloon(string title, string text) => tray.ShowBalloonTip(5000, title, text, ToolTipIcon.Info);

    static bool IsAutostart()
    {
        using var k = Registry.CurrentUser.OpenSubKey(RunKey);
        return k?.GetValue(AppName) != null;
    }

    void ToggleAutostart()
    {
        using var k = Registry.CurrentUser.OpenSubKey(RunKey, true)!;
        if (IsAutostart()) k.DeleteValue(AppName, false);
        else k.SetValue(AppName, $"\"{Environment.ProcessPath}\"");
        autostartItem.Checked = IsAutostart();
    }

    protected override void ExitThreadCore()
    {
        cts.Cancel();
        tray.Visible = false;
        tray.Dispose();
        Log.Write("Beendet");
        base.ExitThreadCore();
    }
}

static class Log
{
    public static string FilePath => Path.Combine(AppContext.BaseDirectory, "CloudyaCallBridge.log");
    static readonly object Gate = new();
    public static void Write(string msg)
    {
        lock (Gate)
        {
            try { File.AppendAllText(FilePath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {msg}{Environment.NewLine}"); } catch { }
        }
    }
}

static class Program
{
    [STAThread]
    static void Main()
    {
        using var mutex = new Mutex(true, "Global\\CloudyaCallBridge", out var first);
        if (!first) return;
        ApplicationConfiguration.Initialize();
        Application.Run(new TrayApp());
    }
}
