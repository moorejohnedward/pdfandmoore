using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Web.WebView2.Core;
using System.Windows;
using Microsoft.Win32;

namespace PdfAndMoore.Services;

/// <summary>
/// Receives requests from the editor (JavaScript) and answers them.
/// Every request looks like { id, cmd, args } and gets a reply { type: "reply", id, ok, result | error }.
/// </summary>
public sealed class HostBridge
{
    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    private readonly MainWindow _window;
    private readonly CoreWebView2 _web;
    private readonly HtmlToPdfService _htmlToPdf;
    private readonly SettingsStore _settings = new();
    private readonly RecentFiles _recent = new();
    private readonly ClaudeClient _claude = new();
    private readonly MailSettingsStore _mailStore = new();
    private readonly MailService _mail = new();
    private readonly PhoneSignService _phoneSign = new();

    private const string OpenFilter =
        "All supported files|*.pdf;*.docx;*.doc;*.docm;*.dotx;*.dot;*.xlsx;*.xlsm;*.xls;*.xlsb;*.csv;*.tsv;*.ods;*.odp;*.pptx;*.ppt;*.pptm;*.ppsx;*.png;*.jpg;*.jpeg;*.gif;*.bmp;*.webp;*.tif;*.tiff;*.heic;*.heif;*.avif;*.txt;*.md;*.html;*.htm;*.rtf;*.odt;*.json;*.xml|" +
        "PDF files (*.pdf)|*.pdf|" +
        "Word documents (*.docx, *.doc, *.rtf, *.odt)|*.docx;*.doc;*.docm;*.dotx;*.dot;*.rtf;*.odt|" +
        "Excel workbooks (*.xlsx, *.xls, *.csv)|*.xlsx;*.xlsm;*.xls;*.xlsb;*.csv;*.tsv;*.ods|" +
        "PowerPoint (*.pptx, *.ppt)|*.pptx;*.ppt;*.pptm;*.ppsx;*.odp|" +
        "Pictures and scans|*.png;*.jpg;*.jpeg;*.gif;*.bmp;*.webp;*.tif;*.tiff;*.heic;*.heif;*.avif|" +
        "Text and web pages|*.txt;*.md;*.html;*.htm;*.rtf;*.json;*.xml|" +
        "All files (*.*)|*.*";

    public HostBridge(MainWindow window, CoreWebView2 web, HtmlToPdfService htmlToPdf)
    {
        _window = window;
        _web = web;
        _htmlToPdf = htmlToPdf;
        // Sign on your phone (v9.6): the phone talks to a background thread; the page is told on the UI thread.
        _phoneSign.PhoneConnected += () => _window.Dispatcher.BeginInvoke(() => SendEvent("phoneSignConnected", null));
        _phoneSign.SignatureReceived += dataUrl => _window.Dispatcher.BeginInvoke(() => SendEvent("phoneSignature", new { dataUrl }));
    }

    /// <summary>Who is signed in, for the round initial button in the top bar (v9.9).</summary>
    public static object ProfileInfo()
    {
        Profile? p = Profiles.Current;
        return new
        {
            name = p?.Name ?? "",
            initial = p?.Initial ?? "",
            color = p?.Color ?? "#FF7A59",
            hasPin = p?.HasPin ?? false,
            people = Profiles.Count,
        };
    }

    /// <summary>Stops anything still listening on the network (called when the window closes).</summary>
    public void Shutdown() => _phoneSign.Stop();

    /// <summary>Send an event the editor did not ask for (e.g. "open this file").</summary>
    public void SendEvent(string name, object? data)
    {
        _web.PostWebMessageAsJson(MainWindow.ToJson(new { type = "event", name, data }));
    }

    public async Task HandleAsync(string message)
    {
        int id = 0;
        try
        {
            using var doc = JsonDocument.Parse(message);
            JsonElement root = doc.RootElement;
            id = root.GetProperty("id").GetInt32();
            string cmd = root.GetProperty("cmd").GetString() ?? "";
            JsonElement args = root.TryGetProperty("args", out var a) ? a.Clone() : default;
            object? result = await RunAsync(id, cmd, args);
            Reply(id, true, result, null);
        }
        catch (Exception ex)
        {
            Reply(id, false, null, ex.Message);
        }
    }

    private void Reply(int id, bool ok, object? result, string? error)
    {
        _web.PostWebMessageAsJson(MainWindow.ToJson(new { type = "reply", id, ok, result, error }));
    }

    private async Task<object?> RunAsync(int id, string cmd, JsonElement args)
    {
        switch (cmd)
        {
            case "ready":
                _window.OnEditorReady();
                return true;

            case "openFiles":
                return OpenFiles(Bool(args, "multiple"), Str(args, "filter") ?? "all");

            case "readPath":
            {
                string path = Str(args, "path") ?? throw new ArgumentException("No file path given.");
                byte[] bytes = await File.ReadAllBytesAsync(path);
                if (path.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase)) _recent.Add(path);
                return new { name = Path.GetFileName(path), path, base64 = Convert.ToBase64String(bytes) };
            }

            case "saveFile":
                return await SaveFileAsync(
                    Str(args, "name") ?? "Untitled.pdf",
                    Str(args, "path"),
                    Bool(args, "saveAs"),
                    Str(args, "base64") ?? "");

            // ---- Sign on your phone (v9.6) ----
            case "phoneSignStart":
                return _phoneSign.Start();

            case "phoneSignStop":
                _phoneSign.Stop();
                return true;

            case "htmlToPdf":
            {
                byte[] pdf = await _htmlToPdf.ConvertAsync(Str(args, "html") ?? "", Bool(args, "landscape"));
                return Convert.ToBase64String(pdf);
            }

            case "getSettings":
                // Never hand the API key to the web side; it only learns whether one is saved.
                return _settings.Load().WithoutKey();

            case "saveSettings":
            {
                // A blank key means "keep the saved one"; clearApiKey removes it.
                string newKey = (Str(args, "apiKey") ?? "").Trim();
                string keep = Bool(args, "clearApiKey") ? "" : _settings.Load().ApiKey;
                _settings.Save(new AppSettings
                {
                    ApiKey = newKey.Length > 0 ? newKey : keep,
                    Model = Str(args, "model") ?? "claude-sonnet-5-5",
                    UserName = Str(args, "userName") ?? "",
                    ClaudeMode = Str(args, "claudeMode") ?? "",
                    ClaudeWhere = Str(args, "claudeWhere") ?? "app",
                    LocalModel = Str(args, "localModel") ?? "",
                });
                return true;
            }

            case "openClaudeWeb":
                OpenClaude(Str(args, "hint"));
                return true;

            case "sendToClaudeWeb":
            {
                // Put the text or picture on the clipboard, then bring Claude up so it can be pasted.
                string? text = Str(args, "text");
                string? image = Str(args, "imageBase64");
                if (!string.IsNullOrEmpty(image)) ClipboardHelper.SetPng(Convert.FromBase64String(image));
                else ClipboardHelper.SetText(text ?? "");
                OpenClaude(Str(args, "hint"));
                return true;
            }

            case "getRecent":
                return _recent.Load();

            case "setState":
                _window.SetDocumentState(Bool(args, "dirty"), Str(args, "title"),
                    (Str(args, "unsaved") ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries));
                return true;

            case "cancelClose":
                _window.CancelPendingClose();
                return true;

            case "openExternal":
                OpenInBrowser(Str(args, "url") ?? "");
                return true;

            case "claude":
            {
                AppSettings s = _settings.Load();
                if (string.IsNullOrWhiteSpace(s.ApiKey))
                    throw new InvalidOperationException("Add your Claude API key in Settings first.");
                string body = Str(args, "body") ?? "{}";
                // Stream each piece of the reply to the editor as it arrives.
                return await _claude.StreamAsync(body, s.ApiKey, text =>
                    _web.PostWebMessageAsJson(MainWindow.ToJson(new { type = "stream", id, text })));
            }

            // ---- Digital IDs (certificate signatures) ----
            case "listDigitalIds":
                return DigitalIdService.List();

            case "createDigitalId":
                return DigitalIdService.Create(Str(args, "name") ?? "", Str(args, "email"), Str(args, "org"));

            case "importDigitalId":
            {
                var dialog = new OpenFileDialog
                {
                    Title = "Import a digital ID",
                    Filter = "Digital ID (*.pfx, *.p12)|*.pfx;*.p12|All files (*.*)|*.*",
                };
                if (dialog.ShowDialog(_window) != true) return null;
                return DigitalIdService.Import(dialog.FileName, Str(args, "password") ?? "");
            }

            case "exportDigitalId":
            {
                byte[] pfx = DigitalIdService.Export(Str(args, "thumbprint") ?? "", Str(args, "password") ?? "");
                var dialog = new SaveFileDialog
                {
                    Title = "Back up your digital ID",
                    FileName = "My digital ID.pfx",
                    DefaultExt = "pfx",
                    Filter = "Digital ID (*.pfx)|*.pfx",
                    OverwritePrompt = true,
                };
                if (dialog.ShowDialog(_window) != true) return null;
                await File.WriteAllBytesAsync(dialog.FileName, pfx);
                return dialog.FileName;
            }

            case "signCms":
            {
                byte[] data = Convert.FromBase64String(Str(args, "dataBase64") ?? "");
                return Convert.ToBase64String(DigitalIdService.Sign(Str(args, "thumbprint") ?? "", data));
            }

            // ---- Built-in Word / Excel / PowerPoint editors ----
            case "editOffice":
            {
                string path = Str(args, "path") ?? throw new ArgumentException("No file path given.");
                MainWindow.OpenInEditor(path);
                return true;
            }

            case "openOffice":
            {
                var dialog = new OpenFileDialog
                {
                    Title = "Open a Word, Excel or PowerPoint file",
                    Multiselect = true,
                    Filter = OfficeTypes.OpenFilter,
                };
                if (dialog.ShowDialog(_window) != true) return null;
                foreach (string path in dialog.FileNames)
                {
                    if (OfficeTypes.EditorFor(path) != null) MainWindow.OpenInEditor(path);
                }
                return null;
            }

            case "newOffice":
            {
                string kind = Str(args, "kind") ?? "word";
                if (!OfficeTypes.IsKind(kind)) throw new ArgumentException("Unknown kind of file: " + kind);
                MainWindow.NewOfficeFile(kind);
                return null;
            }

            case "setDefaultApp":
                return FileAssociations.Register(openSettings: true);

            case "checkUpdates":
                _window.ShowUpdates();
                return null;

            // ---- Profiles (v9.9) ----
            case "getProfile":
                return ProfileInfo();

            case "manageProfiles":
                return _window.ManagePeople();

            case "signOut":
                // Let this reply reach the page first, then close the windows.
                _ = _window.Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, () => App.SignOut());
                return null;

            case "appVersion":
                return UpdateService.CurrentVersion.ToString(3);

            case "getUpdatePrefs":
                return new { checkOnStartup = UpdateService.CheckOnStartup };

            case "setUpdatePrefs":
                UpdateService.CheckOnStartup = Bool(args, "checkOnStartup");
                return true;

            // ---- Look & feel (v9) ----
            case "getUiPrefs":
                return UiPrefs.Load();

            case "setUiPrefs":
            {
                var prefs = new UiPrefs { Theme = Str(args, "theme") ?? "dark", TextSize = Str(args, "textSize") ?? "large" };
                prefs.Save();
                _window.ApplyTheme(prefs.Theme);
                return true;
            }

            // ---- Mail tab (v9) ----
            case "mailGetSettings":
                return MailSettingsStore.ToClient(_mailStore.Load());

            case "mailSaveSettings":
            {
                MailSettings saved = _mailStore.FromClient(Str(args, "json") ?? "{}");
                _mailStore.Save(saved);
                return MailSettingsStore.ToClient(saved);
            }

            case "mailTest":
                await _mail.TestAsync(MailAccountById(Str(args, "accountId")));
                return true;

            case "mailFetch":
            {
                // Newest messages of one folder ("INBOX" by default) for every signed-in account, or one account.
                // skip = how many newest messages are already loaded (for "Load older").
                MailSettings ms = _mailStore.Load();
                string? only = Str(args, "accountId");
                string mailbox = Str(args, "mailbox") ?? "INBOX";
                int count = Int(args, "count") ?? ms.FetchCount;
                int skip = Int(args, "skip") ?? 0;
                var errors = new List<string>();
                var totals = new Dictionary<string, int>();
                var jobs = ms.Accounts
                    .Where(a => !string.IsNullOrEmpty(a.ProtectedPassword) && (only == null || a.Id == only))
                    .Select(async a =>
                    {
                        try
                        {
                            var page = await _mail.FetchAsync(a, mailbox, count, skip);
                            lock (totals) totals[a.Id] = page.Total;
                            return page.Messages;
                        }
                        catch (Exception ex) { lock (errors) errors.Add($"{a.Email}: {ex.Message}"); return new List<MailSummary>(); }
                    });
                var results = await Task.WhenAll(jobs);
                return new { messages = results.SelectMany(r => r), errors, totals };
            }

            case "mailFolders":
                return await _mail.ListFoldersAsync(MailAccountById(Str(args, "accountId")));

            case "mailSearch":
            {
                MailSettings ms = _mailStore.Load();
                string query = Str(args, "query") ?? "";
                string? only = Str(args, "accountId");
                int max = Math.Clamp(Int(args, "max") ?? 100, 1, 500);
                var errors = new List<string>();
                var totals = new Dictionary<string, int>();
                var jobs = ms.Accounts
                    .Where(a => !string.IsNullOrEmpty(a.ProtectedPassword) && (only == null || a.Id == only))
                    .Select(async a =>
                    {
                        try
                        {
                            var page = await _mail.SearchAsync(a, query, max);
                            lock (totals) totals[a.Id] = page.Total;
                            return page.Messages;
                        }
                        catch (Exception ex) { lock (errors) errors.Add($"{a.Email}: {ex.Message}"); return new List<MailSummary>(); }
                    });
                var results = await Task.WhenAll(jobs);
                return new { messages = results.SelectMany(r => r), errors, totals };
            }

            case "mailMoveToLabel":
            {
                // Clean up: move messages out of the inbox into a label ("Clutter"). Nothing is deleted.
                var moved = await _mail.MoveToLabelAsync(MailAccountById(Str(args, "accountId")), Str(args, "mailbox"),
                    UIntList(args, "uids"), Str(args, "label") ?? "Clutter");
                return new { uids = moved };
            }

            case "mailMoveBack":
                return await _mail.MoveBackToInboxAsync(MailAccountById(Str(args, "accountId")), Str(args, "label") ?? "Clutter", UIntList(args, "uids"));

            case "mailMessage":
                return await _mail.GetMessageAsync(MailAccountById(Str(args, "accountId")), Str(args, "mailbox"), UInt(args, "uid"), Bool(args, "peek"));

            case "mailAttachment":
            {
                var (name, bytes) = await _mail.GetAttachmentAsync(MailAccountById(Str(args, "accountId")), Str(args, "mailbox"), UInt(args, "uid"), (int)UInt(args, "index"));
                return new { name, base64 = Convert.ToBase64String(bytes) };
            }

            case "mailSaveAttachment":
            {
                var (name, bytes) = await _mail.GetAttachmentAsync(MailAccountById(Str(args, "accountId")), Str(args, "mailbox"), UInt(args, "uid"), (int)UInt(args, "index"));
                var dialog = new SaveFileDialog { Title = "Save attachment", FileName = name, OverwritePrompt = true, Filter = "All files (*.*)|*.*" };
                if (dialog.ShowDialog(_window) != true) return null;
                await File.WriteAllBytesAsync(dialog.FileName, bytes);
                return dialog.FileName;
            }

            case "mailSend":
            {
                var (account, from, attachments, refs) = ReadOutgoing(args);
                await _mail.SendAsync(account, from, Str(args, "to") ?? "", Str(args, "cc") ?? "", Str(args, "bcc") ?? "",
                    Str(args, "subject") ?? "", Str(args, "body") ?? "", attachments, Str(args, "inReplyTo"), refs);
                return true;
            }

            // ---- Drafts (v9.3): saved in each account's own Gmail Drafts folder ----
            case "mailSaveDraft":
            {
                var (account, from, attachments, refs) = ReadOutgoing(args);
                uint? replace = Int(args, "replaceUid") is int n && n > 0 ? (uint)n : null;
                uint? uid = await _mail.SaveDraftAsync(account, from, Str(args, "to") ?? "", Str(args, "cc") ?? "", Str(args, "bcc") ?? "",
                    Str(args, "subject") ?? "", Str(args, "body") ?? "", attachments, Str(args, "inReplyTo"), refs, replace);
                return new { uid };
            }

            case "mailDeleteDraft":
                await _mail.DeleteDraftAsync(MailAccountById(Str(args, "accountId")), UInt(args, "uid"));
                return true;

            // ---- Changing mail (v9.3): labels, archive, read, star, trash; used by Claude's mail assistant ----
            case "mailModify":
                return await _mail.ModifyAsync(MailAccountById(Str(args, "accountId")), Str(args, "mailbox") ?? "\\All",
                    UIntList(args, "uids"), ReadChange(args));

            case "mailModifyMatching":
                return await _mail.ModifyMatchingAsync(MailAccountById(Str(args, "accountId")), Str(args, "query") ?? throw new ArgumentException("No search given."),
                    ReadChange(args), Int(args, "max") ?? 5000);

            // Claude with tools (the mail assistant): the whole reply at once, as the API's JSON.
            case "claudeRaw":
            {
                AppSettings s = _settings.Load();
                if (string.IsNullOrWhiteSpace(s.ApiKey))
                    throw new InvalidOperationException("Add your Claude API key in Settings first.");
                return await _claude.CompleteAsync(Str(args, "body") ?? "{}", s.ApiKey);
            }

            default:
                throw new NotSupportedException("Unknown command: " + cmd);
        }
    }

    private void OpenClaude(string? hint)
    {
        if (_settings.Load().ClaudeWhere == "browser") OpenInBrowser("https://claude.ai/new");
        else _window.ShowClaudeWindow(hint);
    }

    // ------------------------------------------------------------------
    // Files
    // ------------------------------------------------------------------
    private object[] OpenFiles(bool multiple, string filter)
    {
        var dialog = new OpenFileDialog
        {
            Title = multiple ? "Open files" : "Open a file",
            Multiselect = multiple,
            Filter = filter switch
            {
                "pdf" => "PDF files (*.pdf)|*.pdf",
                "image" => "Pictures|*.png;*.jpg;*.jpeg;*.gif;*.bmp;*.webp;*.tif;*.tiff;*.heic;*.heif|All files (*.*)|*.*",
                "any" => "All files (*.*)|*.*",
                _ => OpenFilter,
            },
        };
        if (dialog.ShowDialog(_window) != true) return Array.Empty<object>();

        var files = new List<object>();
        foreach (string path in dialog.FileNames)
        {
            byte[] bytes = File.ReadAllBytes(path);
            if (path.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase)) _recent.Add(path);
            files.Add(new { name = Path.GetFileName(path), path, base64 = Convert.ToBase64String(bytes) });
        }
        return files.ToArray();
    }

    private async Task<string?> SaveFileAsync(string name, string? path, bool saveAs, string base64)
    {
        byte[] bytes = Convert.FromBase64String(base64);
        string? target = path;

        if (saveAs || string.IsNullOrEmpty(target))
        {
            string ext = Path.GetExtension(name).TrimStart('.').ToLowerInvariant();
            var dialog = new SaveFileDialog
            {
                Title = "Save",
                FileName = name,
                DefaultExt = ext,
                AddExtension = true,
                OverwritePrompt = true,
                Filter = FilterFor(ext),
            };
            if (!string.IsNullOrEmpty(path))
            {
                dialog.InitialDirectory = Path.GetDirectoryName(path);
            }
            if (dialog.ShowDialog(_window) != true) return null;
            target = dialog.FileName;
        }

        // Write to a temporary file first, then swap it in, so a failed save never damages the original.
        string temp = target + ".saving";
        await File.WriteAllBytesAsync(temp, bytes);
        File.Move(temp, target!, overwrite: true);

        if (target!.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase)) _recent.Add(target);
        return target;
    }

    private static string FilterFor(string ext) => ext switch
    {
        "pdf" => "PDF file (*.pdf)|*.pdf",
        "docx" => "Word document (*.docx)|*.docx",
        "xlsx" => "Excel workbook (*.xlsx)|*.xlsx",
        "png" => "PNG image (*.png)|*.png",
        "jpg" => "JPEG image (*.jpg)|*.jpg",
        "txt" => "Text file (*.txt)|*.txt",
        "html" => "Web page (*.html)|*.html",
        "zip" => "Zip file (*.zip)|*.zip",
        _ => "All files (*.*)|*.*",
    };

    public static void OpenInBrowser(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri)) return;
        if (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeMailto) return;
        Process.Start(new ProcessStartInfo(uri.ToString()) { UseShellExecute = true });
    }

    // ------------------------------------------------------------------
    // Small JSON helpers
    // ------------------------------------------------------------------
    private static string? Str(JsonElement args, string name) =>
        args.ValueKind == JsonValueKind.Object && args.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString()
            : null;

    private static int? Int(JsonElement args, string name) =>
        args.ValueKind == JsonValueKind.Object && args.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n)
            ? n
            : null;

    private static uint UInt(JsonElement args, string name) =>
        args.ValueKind == JsonValueKind.Object && args.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetUInt32(out var n)
            ? n
            : throw new ArgumentException("Missing number: " + name);

    private static List<uint> UIntList(JsonElement args, string name)
    {
        var list = new List<uint>();
        if (args.ValueKind == JsonValueKind.Object && args.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array)
            foreach (var x in v.EnumerateArray())
                if (x.ValueKind == JsonValueKind.Number && x.TryGetUInt32(out var n)) list.Add(n);
        return list;
    }

    /// <summary>Account, From address, attachments and thread IDs of an email being sent or saved as a draft.</summary>
    private (MailAccount Account, SendIdentity From, List<MailService.OutgoingAttachment> Attachments, List<string> References) ReadOutgoing(JsonElement args)
    {
        MailAccount account = MailAccountById(Str(args, "accountId"));
        string fromAddress = Str(args, "from") ?? "";
        SendIdentity from = account.Identities.FirstOrDefault(i => i.Address.Equals(fromAddress, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException("Pick a From address.");
        var attachments = new List<MailService.OutgoingAttachment>();
        if (args.TryGetProperty("attachments", out var atts) && atts.ValueKind == JsonValueKind.Array)
            foreach (var att in atts.EnumerateArray())
                attachments.Add(new MailService.OutgoingAttachment(Str(att, "name") ?? "attachment", Convert.FromBase64String(Str(att, "base64") ?? "")));
        var refs = new List<string>();
        if (args.TryGetProperty("references", out var r) && r.ValueKind == JsonValueKind.Array)
            foreach (var x in r.EnumerateArray()) if (x.GetString() is { } v) refs.Add(v);
        return (account, from, attachments, refs);
    }

    private static MailChange ReadChange(JsonElement args) =>
        args.ValueKind == JsonValueKind.Object && args.TryGetProperty("change", out var c) && c.ValueKind == JsonValueKind.Object
            ? JsonSerializer.Deserialize<MailChange>(c.GetRawText(), JsonOptions) ?? new MailChange()
            : throw new ArgumentException("No change given.");

    private MailAccount MailAccountById(string? id) =>
        _mailStore.Load().Accounts.FirstOrDefault(a => a.Id == id)
        ?? throw new InvalidOperationException("That email account isn't set up anymore. Check Settings › Email accounts.");

    private static bool Bool(JsonElement args, string name) =>
        args.ValueKind == JsonValueKind.Object && args.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;
}
