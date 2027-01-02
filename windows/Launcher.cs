using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;

[assembly: System.Reflection.AssemblyTitle("DuMate Proxy")]
[assembly: System.Reflection.AssemblyDescription("Local control panel for DuMate Proxy")]
[assembly: System.Reflection.AssemblyProduct("DuMate Proxy for Windows")]
[assembly: System.Reflection.AssemblyVersion("1.0.5.0")]
[assembly: System.Runtime.Versioning.TargetFramework(".NETFramework,Version=v4.8")]

internal static class Launcher
{
    internal static readonly int RestoreMessage = RegisterWindowMessage("DuMateProxy.ControlPanel.Show");

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegisterWindowMessage(string message);

    [DllImport("user32.dll")]
    private static extern bool PostMessage(IntPtr window, int message, IntPtr wParam, IntPtr lParam);

    [STAThread]
    private static void Main(string[] args)
    {
        var updater = new WindowsUpdater(LocalAppData());
        bool activate = args.Length == 1 && args[0] == "--activate-update";
        if (args.Length == 0)
        {
            string installed = updater.FindInstalledUpdate(WindowsUpdater.Current);
            if (installed != null)
            {
                try { WindowsUpdater.Launch(installed, false); return; }
                catch (Win32Exception) {}
            }
        }

        string next;
        bool first;
        using (var mutex = new Mutex(true, @"Local\DuMateProxy.ControlPanel", out first))
        {
            if (!first)
            {
                PostMessage(new IntPtr(0xffff), RestoreMessage, IntPtr.Zero, IntPtr.Zero);
                return;
            }
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            using (var window = new ProxyWindow(AppDomain.CurrentDomain.BaseDirectory))
            {
                if (activate)
                    window.Shown += delegate { window.ActivateUpdate(updater); };
                Application.Run(window);
                next = window.PendingUpdate;
            }
            mutex.ReleaseMutex();
        }
        if (next != null)
        {
            try { WindowsUpdater.Launch(next, true); }
            catch (Win32Exception)
            {
                MessageBox.Show(UiLanguage.Text("updateLaunchError", UiLanguage.Default()), "DuMate Proxy",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }
    }

    internal static string LocalAppData()
    {
        string local = Environment.GetEnvironmentVariable("LOCALAPPDATA");
        return String.IsNullOrEmpty(local) ? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData) : local;
    }

}

internal sealed class ProxyWindow : Form
{
    private const string BaseUrl = "http://127.0.0.1:8787/v1";
    private static readonly Color Ink = Color.FromArgb(23, 37, 62);
    private static readonly Color Muted = Color.FromArgb(66, 84, 110);
    private static readonly Color Canvas = Color.FromArgb(244, 247, 252);
    private static readonly Color Border = Color.FromArgb(208, 218, 232);
    private static readonly Color Blue = Color.FromArgb(32, 79, 196);
    private static readonly Color Red = Color.FromArgb(153, 34, 39);
    private static readonly Color Green = Color.FromArgb(0, 110, 78);

    private readonly string packageRoot;
    private readonly string localData;
    private readonly Label stateLabel;
    private readonly Label keyLocationLabel;
    private readonly Label detailLabel;
    private readonly Label feedbackLabel;
    private readonly TextBox modelBox;
    private readonly TextBox keyBox;
    private readonly Button startButton;
    private readonly Button stopButton;
    private readonly Button copyModel;
    private readonly Button copyKey;
    private readonly LinkLabel openFolder;
    private readonly NotifyIcon tray;
    private readonly ToolStripMenuItem trayStop;
    private readonly ToolStripMenuItem trayShow;
    private readonly ToolStripMenuItem trayExit;
    private readonly ComboBox languagePicker;
    private readonly Button updateButton;
    private readonly Label updateLabel;
    private readonly CancellationTokenSource updateLifetime = new CancellationTokenSource();
    private string updateMessage = "updateCurrent";
    private string updateVersion;
    internal string PendingUpdate { get; private set; }
    private readonly Dictionary<Control, string> translated = new Dictionary<Control, string>();
    private readonly Dictionary<Control, string> accessible = new Dictionary<Control, string>();
    private readonly JavaScriptSerializer messages = new JavaScriptSerializer();
    private readonly WindowsKeyStore windowsKeys = new WindowsKeyStore("DuMateProxyDesktop.LocalApiKey");
    private readonly List<RequestSummary> requestHistory = new List<RequestSummary>();
    private readonly string reportName = "DuMate-models-" + Guid.NewGuid().ToString("N") + ".html";
    private const int HistoryLimit = 500;
    private bool usageInMemory;

    private Process worker;
    private string proxyKey;
    private string keyFile;
    private string temporaryKey;
    private bool keyInCredentialManager;
    private string lastError;
    private string defaultModel;
    private int language = UiLanguage.Default();
    private string statusTitle = "idle";
    private string statusDetail = "idleDetail";
    private string statusCode;
    private string feedback;
    private bool builtinCatalog;
    private bool stopping;
    private bool quitRequested;
    private bool trayNoticeShown;

    internal ProxyWindow(string root)
    {
        packageRoot = root;
        localData = Launcher.LocalAppData();

        Text = "DuMate Proxy";
        Icon = System.Drawing.Icon.ExtractAssociatedIcon(Application.ExecutablePath) ?? SystemIcons.Application;
        Font = new Font("Segoe UI", 10F);
        AutoScaleDimensions = new SizeF(96F, 96F);
        AutoScaleMode = AutoScaleMode.Dpi;
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(650, 590);
        MinimumSize = new Size(490, 440);
        BackColor = Canvas;
        ForeColor = Ink;

        var viewport = new Panel { Dock = DockStyle.Fill, AutoScroll = true };
        Controls.Add(viewport);
        var page = Stack();
        page.Dock = DockStyle.Top;
        page.Padding = new Padding(22, 18, 22, 16);
        viewport.Controls.Add(page);

        var header = new TableLayoutPanel {
            AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, ColumnCount = 2, RowCount = 1
        };
        header.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        header.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        header.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        header.Controls.Add(TextLabel("DuMate Proxy", 24, true, Ink), 0, 0);
        languagePicker = new ComboBox {
            DropDownStyle = ComboBoxStyle.DropDownList, Anchor = AnchorStyles.Right, Width = 145
        };
        foreach (string name in UiLanguage.Names) languagePicker.Items.Add(name);
        languagePicker.SelectedIndex = language;
        var languageControl = Stack();
        Add(languageControl, Translate(TextLabel("", 9, false, Muted), "language"), 1);
        Add(languageControl, languagePicker, 0);
        header.Controls.Add(languageControl, 1, 0);
        Add(page, header, 3);
        var subtitle = Translate(TextLabel("", 10, false, Muted), "subtitle");
        Add(page, subtitle, 16);
        LimitWrap(page, subtitle, 48);

        var statusCard = Stack();
        statusCard.BackColor = Color.White;
        statusCard.Padding = new Padding(16, 12, 16, 12);
        stateLabel = TextLabel("", 15, true, Ink);
        detailLabel = TextLabel("", 10, false, Muted);
        Add(statusCard, stateLabel, 4);
        Add(statusCard, detailLabel, 9);
        var controls = new FlowLayoutPanel { AutoSize = true, WrapContents = false };
        startButton = ActionButton("start", Blue, Color.White);
        stopButton = ActionButton("stop", Color.White, Red);
        startButton.Click += delegate { StartProxy(); };
        stopButton.Click += delegate { StopProxy(); };
        controls.Controls.Add(startButton);
        controls.Controls.Add(stopButton);
        Add(statusCard, controls, 5);
        var tools = new FlowLayoutPanel { AutoSize = true, WrapContents = true };
        var diagnostics = ActionButton("copyDiagnostic", Color.White, Blue);
        diagnostics.Click += delegate { CopyDiagnostic(); };
        tools.Controls.Add(diagnostics);
        var analytics = ActionButton("openAnalytics", Color.White, Blue);
        analytics.Click += delegate { OpenAnalytics(); };
        tools.Controls.Add(analytics);
        updateButton = ActionButton("checkUpdate", Color.White, Blue);
        updateButton.Click += async delegate { await CheckUpdateAsync(); };
        tools.Controls.Add(updateButton);
        Add(statusCard, tools, 3);
        updateLabel = TextLabel("", 9, false, Muted);
        Add(statusCard, updateLabel, 0);
        LimitWrap(statusCard, updateLabel, 34);
        Add(page, statusCard, 14);
        LimitWrap(statusCard, detailLabel, 34);

        var settings = Stack();
        settings.BackColor = Color.White;
        settings.Padding = new Padding(16, 12, 16, 12);
        Add(settings, Translate(TextLabel("", 14, true, Ink), "settings"), 3);
        var settingHelp = Translate(TextLabel("", 10, false, Muted), "settingsHelp");
        Add(settings, settingHelp, 10);
        LimitWrap(settings, settingHelp, 34);

        var fields = new TableLayoutPanel {
            AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 3, RowCount = 0, Margin = Padding.Empty,
        };
        fields.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        fields.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        fields.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

        var urlCopy = ActionButton("copyUrl", Color.White, Blue);
        urlCopy.Click += delegate { CopyValue(BaseUrl, "copiedUrl"); };
        AddField(fields, "urlField", ValueBox(BaseUrl), urlCopy);
        AddField(fields, "portField", Translate(ValueBox(""), "portValue"), null);

        modelBox = ValueBox("");
        copyModel = ActionButton("copyModel", Color.White, Blue);
        copyModel.Click += delegate { CopyValue(defaultModel, "copiedModel"); };
        AddField(fields, "modelField", modelBox, copyModel);

        keyBox = ValueBox("");
        copyKey = ActionButton("copyKey", Color.White, Blue);
        copyKey.Click += delegate { CopyKey(); };
        AddField(fields, "keyField", keyBox, copyKey);
        Add(settings, fields, 7);

        openFolder = Translate(new LinkLabel {
            AutoSize = true, LinkColor = Blue, ActiveLinkColor = Blue
        }, "openFolder");
        openFolder.LinkClicked += delegate { OpenKeyFolder(); };
        keyLocationLabel = TextLabel("", 9, false, Muted);
        Add(settings, keyLocationLabel, 4);
        LimitWrap(settings, keyLocationLabel, 34);
        Add(settings, openFolder, 3);
        feedbackLabel = TextLabel("", 9, false, Muted);
        Add(settings, feedbackLabel, 0);
        Add(page, settings, 12);

        var instructions = Translate(TextLabel("", 10, false, Muted), "footer");
        Add(page, instructions, 0);
        LimitWrap(page, instructions, 48);

        var menu = new ContextMenuStrip();
        trayShow = new ToolStripMenuItem("", null, delegate { RestoreWindow(); });
        menu.Items.Add(trayShow);
        trayStop = new ToolStripMenuItem("", null, delegate { StopProxy(); });
        menu.Items.Add(trayStop);
        menu.Items.Add(new ToolStripSeparator());
        trayExit = new ToolStripMenuItem("", null, delegate { ExitTool(); });
        menu.Items.Add(trayExit);
        tray = new NotifyIcon { Icon = Icon, Text = "DuMate Proxy", ContextMenuStrip = menu, Visible = true };
        tray.MouseClick += delegate(object sender, MouseEventArgs e) {
            if (e.Button == MouseButtons.Left) RestoreWindow();
        };
        tray.BalloonTipClicked += delegate { RestoreWindow(); };

        FormClosing += WindowClosing;
        FormClosed += delegate {
            updateLifetime.Cancel();
            tray.Visible = false;
            tray.Dispose();
            menu.Dispose();
        };
        languagePicker.SelectedIndexChanged += delegate {
            int selected = languagePicker.SelectedIndex;
            if (selected < 0) return;
            language = selected;
            UiLanguage.Save(language);
            ApplyLanguage();
        };
        Shown += delegate { StartProxy(); };
        ApplyLanguage();
    }

    private static TableLayoutPanel Stack()
    {
        var panel = new TableLayoutPanel {
            AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1, RowCount = 0, Margin = Padding.Empty,
        };
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        return panel;
    }

    private static void Add(TableLayoutPanel panel, Control control, int bottom)
    {
        int row = panel.RowCount++;
        panel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        control.Margin = new Padding(0, 0, 0, bottom);
        control.Dock = DockStyle.Fill;
        panel.Controls.Add(control, 0, row);
    }

    private Label TextLabel(string text, float size, bool bold, Color color)
    {
        return new Label {
            AutoSize = true, Text = text, ForeColor = color,
            Font = new Font(Font.FontFamily, size, bold ? FontStyle.Bold : FontStyle.Regular),
            UseMnemonic = false,
        };
    }

    private static void LimitWrap(Control parent, Label label, int padding)
    {
        parent.SizeChanged += delegate {
            if (parent.ClientSize.Width > padding)
                label.MaximumSize = new Size(parent.ClientSize.Width - padding, 0);
        };
    }

    private Button ActionButton(string key, Color background, Color foreground)
    {
        var button = new Button {
            AutoSize = true, MinimumSize = new Size(88, 32),
            Padding = new Padding(8, 3, 8, 3), Margin = new Padding(0, 0, 8, 0),
            BackColor = background, ForeColor = foreground, FlatStyle = FlatStyle.Flat,
            UseVisualStyleBackColor = false,
        };
        button.FlatAppearance.BorderColor = background == Color.White ? Border : background;
        return Translate(button, key);
    }

    private static TextBox ValueBox(string text)
    {
        return new TextBox {
            Text = text, ReadOnly = true, BorderStyle = BorderStyle.FixedSingle,
            BackColor = Canvas, ForeColor = Ink, TabStop = false,
        };
    }

    private void AddField(TableLayoutPanel fields, string name, TextBox value, Button button)
    {
        int row = fields.RowCount++;
        fields.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        var label = Translate(TextLabel("", 10, true, Ink), name);
        label.Anchor = AnchorStyles.Left;
        label.Margin = new Padding(0, 3, 12, 3);
        value.Anchor = AnchorStyles.Left | AnchorStyles.Right;
        value.Margin = new Padding(0, 4, 8, 4);
        accessible.Add(value, name);
        fields.Controls.Add(label, 0, row);
        fields.Controls.Add(value, 1, row);
        if (button != null)
        {
            button.Anchor = AnchorStyles.Left | AnchorStyles.Right;
            button.Margin = new Padding(0, 3, 0, 3);
            fields.Controls.Add(button, 2, row);
        }
        else
        {
            fields.SetColumnSpan(value, 2);
        }
    }

    private string T(string key)
    {
        return UiLanguage.Text(key, language);
    }

    private TControl Translate<TControl>(TControl control, string key) where TControl : Control
    {
        translated.Add(control, key);
        control.Text = T(key);
        return control;
    }

    private void ApplyLanguage()
    {
        foreach (var entry in translated) entry.Key.Text = T(entry.Value);
        foreach (var entry in accessible) entry.Key.AccessibleName = T(entry.Value);
        languagePicker.AccessibleName = T("language");
        trayShow.Text = T("trayShow");
        trayStop.Text = T("stop");
        trayExit.Text = T("trayExit");
        feedbackLabel.Text = feedback == null ? "" : T(feedback);
        RenderUpdate();
        RenderStatus();
    }

    private void UpdateButtons()
    {
        startButton.Enabled = worker == null && !quitRequested;
        startButton.BackColor = startButton.Enabled ? Blue : Canvas;
        startButton.FlatAppearance.BorderColor = startButton.Enabled ? Blue : Border;
        stopButton.Enabled = worker != null && !stopping;
        trayStop.Enabled = stopButton.Enabled;
        copyModel.Enabled = worker != null && !stopping && !String.IsNullOrEmpty(defaultModel);
        modelBox.Text = defaultModel ?? T(statusTitle == "ready" ? "modelChoose" : "modelPending");
        copyKey.Enabled = proxyKey != null;
        openFolder.Enabled = keyFile != null;
        if (keyFile != null)
        {
            keyBox.Text = T("keySavedFile");
            keyLocationLabel.Text = String.Format(T("keyFileLocation"), Path.GetFileName(Path.GetDirectoryName(keyFile)));
        }
        else if (keyInCredentialManager)
        {
            keyBox.Text = T("keySavedWindows");
            keyLocationLabel.Text = T("keySavedWindowsDetail");
        }
        else if (proxyKey != null)
        {
            keyBox.Text = T("keyTemporary");
            keyLocationLabel.Text = T("keyTemporaryDetail");
        }
        else
        {
            keyBox.Text = T("keyPending");
            keyLocationLabel.Text = T("keyPendingDetail");
        }
    }

    private void SetStatus(string title, string description, Color color, string code = null)
    {
        statusTitle = title;
        statusDetail = description;
        statusCode = code;
        stateLabel.ForeColor = color;
        RenderStatus();
    }

    private void RenderStatus()
    {
        stateLabel.Text = T(statusTitle);
        detailLabel.Text = T(statusDetail);
        if (!String.IsNullOrEmpty(statusCode))
            detailLabel.Text += Environment.NewLine + String.Format(T("diagnostic"), statusCode);
        tray.Text = "DuMate Proxy · " + stateLabel.Text;
        UpdateButtons();
    }

    private static string ErrorDetail(string code, string fallback)
    {
        if (code != null && code.StartsWith("KEY_STORAGE", StringComparison.Ordinal))
            return "error.KEY_STORAGE";
        string name = "error." + code;
        return UiLanguage.Contains(name) ? name : fallback;
    }

    private void StartProxy()
    {
        if (worker != null || quitRequested) return;
        var executable = Path.Combine(packageRoot, "runtime", "node.exe");
        var script = Path.Combine(packageRoot, "start-proxy.mjs");
        if (!File.Exists(executable) || !File.Exists(script))
        {
            SetStatus("startFailed", "extract", Red, "PACKAGE_FILES");
            return;
        }

        lastError = null;
        stopping = false;
        usageInMemory = false;
        PrepareProxyKey();
        var info = new ProcessStartInfo(executable, "\"" + script + "\" --managed-key") {
            WorkingDirectory = packageRoot,
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        info.EnvironmentVariables.Remove("NODE_OPTIONS");
        info.EnvironmentVariables.Remove("NODE_USE_ENV_PROXY");

        var process = new Process { StartInfo = info, EnableRaisingEvents = true };
        process.OutputDataReceived += delegate(object sender, DataReceivedEventArgs e) {
            if (e.Data != null) OnUiThread(delegate { ReadStatus(process, e.Data); });
        };
        process.ErrorDataReceived += delegate {};
        process.Exited += delegate {
            Task.Run(delegate {
                process.WaitForExit();
                OnUiThread(delegate { WorkerExited(process); });
            });
        };
        worker = process;
        SetStatus("starting", "startingDetail", Blue);
        try
        {
            process.Start();
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
        }
        catch (Win32Exception)
        {
            worker = null;
            process.Dispose();
            SetStatus("startFailed", "runtime", Red, "BACKEND_START");
            return;
        }

        try
        {
            process.StandardInput.WriteLine(proxyKey);
            process.StandardInput.Flush();
        }
        catch (IOException) { ShowPipeError(process); }
        catch (InvalidOperationException) { ShowPipeError(process); }
    }

    private void ShowPipeError(Process process)
    {
        lastError = "GUI_KEY_PIPE";
        SetStatus("startFailed", "error.GUI_KEY_PIPE", Red, lastError);
        try { process.StandardInput.Close(); }
        catch (IOException) {}
        catch (InvalidOperationException) {}
    }

    public sealed class WorkerStatus
    {
        public string type { get; set; }
        public string model { get; set; }
        public string code { get; set; }
        public string catalogSource { get; set; }
        public bool connected { get; set; }
        public RequestSummary record { get; set; }
        public RequestSummary[] records { get; set; }
    }

    public sealed class RequestSummary
    {
        public string id { get; set; }
        public string at { get; set; }
        public string model { get; set; }
        public bool streaming { get; set; }
        public int? status { get; set; }
        public int? upstreamHttp { get; set; }
        public string outcome { get; set; }
        public long? durationMs { get; set; }
        public long? firstOutputMs { get; set; }
        public bool? doneMarker { get; set; }
        public TokenUsage usage { get; set; }
    }

    public sealed class TokenUsage
    {
        public long? input { get; set; }
        public long? output { get; set; }
        public long? total { get; set; }
        public long? cached { get; set; }
        public long? reasoning { get; set; }
    }

    private void ReadStatus(Process process, string line)
    {
        if (process != worker) return;
        WorkerStatus update;
        try { update = messages.Deserialize<WorkerStatus>(line); }
        catch (ArgumentException) { return; }
        catch (InvalidOperationException) { return; }
        if (update == null) return;
        if (update.type == "usage-history" && update.records != null)
        {
            foreach (var record in update.records) AddRecord(record);
            return;
        }
        if (update.type == "request-summary")
        {
            AddRecord(update.record);
            return;
        }
        if (update.type == "usage-memory")
        {
            usageInMemory = true;
            return;
        }
        if (stopping) return;
        switch (update.type)
        {
            case "waiting":
                SetStatus("waiting", ErrorDetail(update.code, "waitingDetail"), Blue);
                break;
            case "ready":
                defaultModel = update.model;
                builtinCatalog = update.catalogSource == "builtin";
                ShowReady();
                break;
            case "desktop-connection":
                if (update.connected)
                    ShowReady();
                else
                    SetStatus("offline", "offlineDetail", Red);
                break;
            case "error":
                lastError = update.code ?? "PROXY_START";
                SetStatus("startFailed", ErrorDetail(lastError, "error.PROXY_START"), Red, lastError);
                break;
        }
    }

    private void AddRecord(RequestSummary record)
    {
        if (record == null || String.IsNullOrEmpty(record.id) || requestHistory.Any(item => item.id == record.id)) return;
        requestHistory.Add(record);
        if (requestHistory.Count > HistoryLimit) requestHistory.RemoveAt(0);
    }

    private void CopyDiagnostic()
    {
        var text = new StringBuilder();
        text.AppendLine("DuMate Proxy " + typeof(ProxyWindow).Assembly.GetName().Version);
        text.AppendLine(String.Format(T("diagnosticState"), T(statusTitle), statusCode ?? "—"));
        text.AppendLine(T("diagnosticRequests"));
        foreach (var entry in requestHistory.OrderByDescending(row => row.at, StringComparer.Ordinal).Take(8))
        {
            text.AppendLine(String.Format(T("diagnosticEntry"), entry.at, entry.id, entry.model,
                entry.status, entry.outcome, entry.firstOutputMs, entry.durationMs));
        }
        CopyValue(text.ToString(), "copiedDiagnostic");
    }

    private void OpenAnalytics()
    {
        try
        {
            string template = File.ReadAllText(Path.Combine(packageRoot, "analytics", "dashboard.html"), Encoding.UTF8);
            string lang = new[] { "en", "zh-Hans", "zh-Hant" }[language];
            string data = messages.Serialize(new { lang = lang, memory = usageInMemory, records = requestHistory })
                .Replace("<", "\\u003c");
            string path = Path.Combine(Path.GetTempPath(), reportName);
            File.WriteAllText(path, template.Replace("__DUMATE_REPORT_DATA__", data), new UTF8Encoding(false));
            Process.Start(path);
        }
        catch (IOException) { ShowFeedback("analyticsError"); }
        catch (UnauthorizedAccessException) { ShowFeedback("analyticsError"); }
        catch (Win32Exception) { ShowFeedback("analyticsError"); }
    }

    private void ShowReady()
    {
        SetStatus("ready", builtinCatalog ? "readyBuiltin" : "readyDetail", Green);
    }

    private void StopProxy()
    {
        var process = worker;
        if (process == null || stopping) return;
        stopping = true;
        SetStatus("stopping", "stoppingDetail", Blue);
        try { process.StandardInput.Close(); }
        catch (InvalidOperationException) {}
        catch (IOException) {}

        Task.Run(delegate {
            try
            {
                if (!process.WaitForExit(3500)) process.Kill();
            }
            catch (InvalidOperationException) {}
            catch (Win32Exception) {
                OnUiThread(delegate {
                    if (process != worker) return;
                    stopping = false;
                    quitRequested = false;
                    if (PendingUpdate != null)
                    {
                        PendingUpdate = null;
                        updateButton.Enabled = true;
                        SetUpdate("updateStageError");
                    }
                    SetStatus("stopFailed", "stopFailedDetail", Red);
                });
            }
        });
    }

    private void WorkerExited(Process process)
    {
        if (process != worker) return;
        worker = null;
        process.Dispose();
        bool requested = stopping;
        stopping = false;
        defaultModel = null;
        if (quitRequested)
        {
            Close();
            return;
        }
        if (requested)
            SetStatus("stopped", "stoppedDetail", Muted);
        else if (lastError != null)
            SetStatus("startFailed", ErrorDetail(lastError, "error.PROXY_START"), Red, lastError);
        else
            SetStatus("ended", "endedDetail", Red, "BACKEND_EXIT");
    }

    private static string GenerateProxyKey()
    {
        var bytes = new byte[32];
        using (var random = RandomNumberGenerator.Create()) random.GetBytes(bytes);
        return BitConverter.ToString(bytes).Replace("-", "").ToLowerInvariant();
    }

    private static string ReadOrCreateKey(string file, string proposed)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file));
        if (!File.Exists(file))
        {
            try
            {
                using (var stream = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    var bytes = Encoding.ASCII.GetBytes(proposed + Environment.NewLine);
                    stream.Write(bytes, 0, bytes.Length);
                }
            }
            catch (IOException)
            {
                if (!File.Exists(file)) throw;
            }
        }

        var value = File.ReadAllText(file).Trim();
        return Regex.IsMatch(value, @"^[a-f0-9]{64}$") ? value : null;
    }

    private void PrepareProxyKey()
    {
        keyFile = null;
        keyInCredentialManager = false;

        // A previously saved credential stays active if a file location becomes writable again.
        var saved = windowsKeys.Read();
        if (saved != null)
        {
            KeepWindowsKey(saved);
            return;
        }

        var proposed = temporaryKey ?? GenerateProxyKey();
        if (!String.IsNullOrWhiteSpace(localData) && Path.IsPathRooted(localData)
            && !localData.StartsWith(@"\\", StringComparison.Ordinal))
        {
            foreach (var directory in new[] { "DuMate Proxy", "DuMate Proxy Desktop" })
            {
                var candidate = Path.Combine(localData, directory, "api-key.txt");
                string value;
                try { value = ReadOrCreateKey(candidate, proposed); }
                catch (IOException) { continue; }
                catch (UnauthorizedAccessException) { continue; }
                catch (System.Security.SecurityException) { continue; }

                if (value == null) continue;
                keyFile = candidate;
                proxyKey = value;
                temporaryKey = null;
                return;
            }
        }

        saved = windowsKeys.SaveIfMissing(proposed);
        if (saved != null)
        {
            KeepWindowsKey(saved);
            return;
        }

        temporaryKey = proposed;
        proxyKey = proposed;
    }

    private void KeepWindowsKey(string value)
    {
        proxyKey = value;
        temporaryKey = null;
        keyInCredentialManager = true;
    }

    private void CopyKey()
    {
        if (proxyKey != null)
            CopyValue(proxyKey, "copiedKey");
    }

    private void CopyValue(string value, string message)
    {
        try { Clipboard.SetText(value); ShowFeedback(message); }
        catch (ExternalException) { ShowFeedback("clipboardBusy"); }
    }

    private void ShowFeedback(string key)
    {
        feedback = key;
        feedbackLabel.Text = T(key);
    }

    private void OpenKeyFolder()
    {
        if (keyFile == null) return;
        try { Process.Start(Path.GetDirectoryName(keyFile)); }
        catch (Win32Exception) { ShowFeedback("folderError"); }
    }

    private void OnUiThread(Action action)
    {
        if (!IsHandleCreated || IsDisposed) return;
        try { BeginInvoke(action); }
        catch (InvalidOperationException) {}
    }

    private void RestoreWindow()
    {
        Show();
        WindowState = FormWindowState.Normal;
        Activate();
    }

    private void SetUpdate(string key, string version = null)
    {
        updateMessage = key;
        updateVersion = version;
        RenderUpdate();
    }

    private void RenderUpdate()
    {
        updateLabel.Text = String.Format(T(updateMessage), WindowsUpdater.Current.ToString(3), updateVersion);
    }

    private async Task CheckUpdateAsync()
    {
        if (quitRequested || !updateButton.Enabled) return;
        updateButton.Enabled = false;
        bool downloading = false;
        try
        {
            SetUpdate("updateChecking");
            WindowsUpdater.Release release;
            using (var check = CancellationTokenSource.CreateLinkedTokenSource(updateLifetime.Token))
            {
                check.CancelAfter(TimeSpan.FromSeconds(20));
                release = await WindowsUpdater.CheckAsync(WindowsUpdater.Current, check.Token);
            }
            if (IsDisposed || quitRequested) return;
            if (release == null)
            {
                SetUpdate("updateLatest");
                return;
            }

            string version = release.Version.ToString(3);
            SetUpdate("updateAvailable", version);
            string prompt = String.Format(T("updateConfirm"), WindowsUpdater.Current.ToString(3), version);
            if (proxyKey != null && keyFile == null && !keyInCredentialManager)
                prompt += Environment.NewLine + Environment.NewLine + T("updateSessionKey");
            var result = MessageBox.Show(this, prompt, T("checkUpdate"),
                MessageBoxButtons.YesNo, MessageBoxIcon.Information, MessageBoxDefaultButton.Button2);
            if (result != DialogResult.Yes) return;

            downloading = true;
            SetUpdate("updateDownloading", version);
            var updater = new WindowsUpdater(localData);
            string executable;
            using (var download = CancellationTokenSource.CreateLinkedTokenSource(updateLifetime.Token))
            {
                download.CancelAfter(TimeSpan.FromMinutes(8));
                executable = await Task.Run(() => updater.DownloadAsync(release, download.Token));
            }
            if (IsDisposed || quitRequested) return;
            PendingUpdate = executable;
            SetUpdate("updateRestarting", version);
            ExitTool();
        }
        catch (Exception error)
        {
            if (!IsUpdateError(error)) throw;
            if (!IsDisposed && !quitRequested)
                SetUpdate(downloading ? "updateStageError" : "updateCheckError");
        }
        finally
        {
            if (!IsDisposed && PendingUpdate == null) updateButton.Enabled = true;
        }
    }

    private static bool IsUpdateError(Exception error)
    {
        return error is HttpRequestException || error is IOException ||
            error is UnauthorizedAccessException || error is InvalidDataException ||
            error is BadImageFormatException || error is ArgumentException ||
            error is InvalidOperationException || error is OperationCanceledException ||
            error is System.Security.SecurityException;
    }

    internal void ActivateUpdate(WindowsUpdater updater)
    {
        try
        {
            updater.Activate(Application.ExecutablePath, WindowsUpdater.Current);
            SetUpdate("updateInstalled");
        }
        catch (Exception error)
        {
            if (!IsUpdateError(error)) throw;
            SetUpdate("updateActivationError");
        }
    }

    private void ExitTool()
    {
        quitRequested = true;
        if (worker == null) Close();
        else StopProxy();
    }

    private void WindowClosing(object sender, FormClosingEventArgs e)
    {
        if (e.CloseReason != CloseReason.UserClosing || quitRequested || worker == null) return;
        e.Cancel = true;
        Hide();
        if (trayNoticeShown) return;
        trayNoticeShown = true;
        tray.ShowBalloonTip(3000, T("balloonTitle"), T("balloonDetail"), ToolTipIcon.Info);
    }

    protected override void WndProc(ref Message message)
    {
        if (message.Msg == Launcher.RestoreMessage)
        {
            RestoreWindow();
            return;
        }
        base.WndProc(ref message);
    }
}
