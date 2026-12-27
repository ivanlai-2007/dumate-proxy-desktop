using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.IO;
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
[assembly: System.Reflection.AssemblyVersion("1.0.2.0")]
[assembly: System.Runtime.Versioning.TargetFramework(".NETFramework,Version=v4.8")]

internal static class Launcher
{
    internal static readonly int RestoreMessage = RegisterWindowMessage("DuMateProxy.ControlPanel.Show");

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegisterWindowMessage(string message);

    [DllImport("user32.dll")]
    private static extern bool PostMessage(IntPtr window, int message, IntPtr wParam, IntPtr lParam);

    [STAThread]
    private static void Main()
    {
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
            Application.Run(new ProxyWindow(AppDomain.CurrentDomain.BaseDirectory));
        }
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
    private readonly JavaScriptSerializer messages = new JavaScriptSerializer();

    private Process worker;
    private string proxyKey;
    private string keyFile;
    private string temporaryKey;
    private string lastError;
    private string defaultModel;
    private bool builtinCatalog;
    private bool stopping;
    private bool quitRequested;
    private bool trayNoticeShown;

    internal ProxyWindow(string root)
    {
        packageRoot = root;
        localData = Environment.GetEnvironmentVariable("LOCALAPPDATA");
        if (String.IsNullOrEmpty(localData))
            localData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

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

        Add(page, TextLabel("DuMate Proxy", 24, true, Ink), 3);
        Add(page, TextLabel("在這台電腦上，讓 AI 客戶端使用你的 DuMate 帳號。", 10, false, Muted), 16);

        var statusCard = Stack();
        statusCard.BackColor = Color.White;
        statusCard.Padding = new Padding(16, 12, 16, 12);
        stateLabel = TextLabel("尚未啟動", 15, true, Ink);
        detailLabel = TextLabel("啟動後可用下方設定連線。", 10, false, Muted);
        Add(statusCard, stateLabel, 4);
        Add(statusCard, detailLabel, 9);
        var controls = new FlowLayoutPanel { AutoSize = true, WrapContents = false };
        startButton = ActionButton("啟動代理", Blue, Color.White);
        stopButton = ActionButton("停止代理", Color.White, Red);
        startButton.Click += delegate { StartProxy(); };
        stopButton.Click += delegate { StopProxy(); };
        controls.Controls.Add(startButton);
        controls.Controls.Add(stopButton);
        Add(statusCard, controls, 0);
        Add(page, statusCard, 14);
        LimitWrap(statusCard, detailLabel, 34);

        var settings = Stack();
        settings.BackColor = Color.White;
        settings.Padding = new Padding(16, 12, 16, 12);
        Add(settings, TextLabel("客戶端設定", 14, true, Ink), 3);
        var settingHelp = TextLabel("在 AI 客戶端選 OpenAI Compatible，API 類型選 Chat Completions。", 10, false, Muted);
        Add(settings, settingHelp, 10);
        LimitWrap(settings, settingHelp, 34);

        var fields = new TableLayoutPanel {
            AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 3, RowCount = 0, Margin = Padding.Empty,
        };
        fields.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        fields.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        fields.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

        var urlCopy = ActionButton("複製網址", Color.White, Blue);
        urlCopy.Click += delegate { CopyValue(BaseUrl, "已複製 API 位址。"); };
        AddField(fields, "Base URL", ValueBox(BaseUrl), urlCopy);
        AddField(fields, "本機端口", ValueBox("8787（只限這台電腦）"), null);

        modelBox = ValueBox("啟動後顯示");
        copyModel = ActionButton("複製模型", Color.White, Blue);
        copyModel.Click += delegate { CopyValue(defaultModel, "已複製模型名稱。"); };
        AddField(fields, "Model", modelBox, copyModel);

        keyBox = ValueBox("首次啟動時產生");
        copyKey = ActionButton("複製金鑰", Color.White, Blue);
        copyKey.Click += delegate { CopyKey(); };
        AddField(fields, "API Key", keyBox, copyKey);
        Add(settings, fields, 7);

        openFolder = new LinkLabel {
            Text = "開啟金鑰資料夾",
            AutoSize = true,
            LinkColor = Blue,
            ActiveLinkColor = Blue,
            AccessibleName = "開啟儲存 API Key 的資料夾"
        };
        openFolder.LinkClicked += delegate { OpenKeyFolder(); };
        keyLocationLabel = TextLabel("首次啟動代理時取得金鑰。", 9, false, Muted);
        Add(settings, keyLocationLabel, 4);
        LimitWrap(settings, keyLocationLabel, 34);
        Add(settings, openFolder, 3);
        feedbackLabel = TextLabel("", 9, false, Muted);
        Add(settings, feedbackLabel, 0);
        Add(page, settings, 12);

        var instructions = TextLabel("代理運行時請保持 DuMate 已登入。關閉這個視窗只會收到右下角系統匣，點圖示可回來停止代理。", 10, false, Muted);
        Add(page, instructions, 0);
        LimitWrap(page, instructions, 48);

        var menu = new ContextMenuStrip();
        menu.Items.Add("顯示 DuMate Proxy", null, delegate { RestoreWindow(); });
        trayStop = new ToolStripMenuItem("停止代理", null, delegate { StopProxy(); });
        menu.Items.Add(trayStop);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("結束工具", null, delegate { ExitTool(); });
        tray = new NotifyIcon { Icon = Icon, Text = "DuMate Proxy", ContextMenuStrip = menu, Visible = true };
        tray.MouseClick += delegate(object sender, MouseEventArgs e) {
            if (e.Button == MouseButtons.Left) RestoreWindow();
        };
        tray.BalloonTipClicked += delegate { RestoreWindow(); };

        FormClosing += WindowClosing;
        FormClosed += delegate {
            tray.Visible = false;
            tray.Dispose();
            menu.Dispose();
        };
        Shown += delegate { StartProxy(); };
        UpdateButtons();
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

    private static Button ActionButton(string text, Color background, Color foreground)
    {
        var button = new Button {
            Text = text, AutoSize = true, MinimumSize = new Size(88, 32),
            Padding = new Padding(8, 3, 8, 3), Margin = new Padding(0, 0, 8, 0),
            BackColor = background, ForeColor = foreground, FlatStyle = FlatStyle.Flat,
            UseVisualStyleBackColor = false,
        };
        button.FlatAppearance.BorderColor = background == Color.White ? Border : background;
        return button;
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
        var label = TextLabel(name, 10, true, Ink);
        label.Anchor = AnchorStyles.Left;
        label.Margin = new Padding(0, 3, 12, 3);
        value.Anchor = AnchorStyles.Left | AnchorStyles.Right;
        value.Margin = new Padding(0, 4, 8, 4);
        value.AccessibleName = name;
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

    private void UpdateButtons()
    {
        startButton.Enabled = worker == null && !quitRequested;
        startButton.BackColor = startButton.Enabled ? Blue : Canvas;
        startButton.FlatAppearance.BorderColor = startButton.Enabled ? Blue : Border;
        stopButton.Enabled = worker != null && !stopping;
        trayStop.Enabled = stopButton.Enabled;
        copyModel.Enabled = worker != null && !stopping && !String.IsNullOrEmpty(defaultModel);
        copyKey.Enabled = proxyKey != null;
        openFolder.Enabled = keyFile != null;
        if (keyFile != null)
        {
            keyBox.Text = "已儲存，請按右側複製";
            keyLocationLabel.Text = @"金鑰位置  %LOCALAPPDATA%\" + Path.GetFileName(Path.GetDirectoryName(keyFile)) + @"\api-key.txt";
        }
        else if (proxyKey != null)
        {
            keyBox.Text = "本次執行金鑰，請按右側複製";
            keyLocationLabel.Text = "無法寫入本機資料夾，金鑰暫存在記憶體。結束工具後會失效。";
        }
        else
        {
            keyBox.Text = "首次啟動時產生";
            keyLocationLabel.Text = "首次啟動代理時取得金鑰。";
        }
    }

    private void SetStatus(string title, string description, Color color)
    {
        stateLabel.Text = title;
        stateLabel.ForeColor = color;
        detailLabel.Text = description;
        tray.Text = "DuMate Proxy · " + title;
        UpdateButtons();
    }

    private void StartProxy()
    {
        if (worker != null || quitRequested) return;
        var executable = Path.Combine(packageRoot, "runtime", "node.exe");
        var script = Path.Combine(packageRoot, "start-proxy.mjs");
        if (!File.Exists(executable) || !File.Exists(script))
        {
            SetStatus("啟動失敗", "請先把 ZIP 完整解壓，再開啟解壓後的 DuMate Proxy。", Red);
            return;
        }

        lastError = null;
        stopping = false;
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
        SetStatus("正在啟動", "正在尋找 DuMate 桌面版與目前登入的帳號。", Blue);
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
            SetStatus("啟動失敗", "請確認使用 Windows 10 或 11 x64，並已完整解壓這個資料夾。", Red);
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
        lastError = "圖形面板無法把金鑰傳給代理。請完整解壓新版 ZIP 再啟動。"
            + Environment.NewLine + "診斷代碼  GUI_KEY_PIPE";
        SetStatus("啟動失敗", lastError, Red);
        try { process.StandardInput.Close(); }
        catch (IOException) {}
        catch (InvalidOperationException) {}
    }

    public sealed class WorkerStatus
    {
        public string type { get; set; }
        public string message { get; set; }
        public string model { get; set; }
        public string code { get; set; }
        public string catalogSource { get; set; }
        public bool connected { get; set; }
    }

    private void ReadStatus(Process process, string line)
    {
        if (process != worker || stopping) return;
        WorkerStatus update;
        try { update = messages.Deserialize<WorkerStatus>(line); }
        catch (ArgumentException) { return; }
        catch (InvalidOperationException) { return; }
        if (update == null) return;
        switch (update.type)
        {
            case "waiting":
                SetStatus("等候 DuMate 登入", update.message, Blue);
                break;
            case "ready":
                defaultModel = update.model;
                builtinCatalog = update.catalogSource == "builtin";
                modelBox.Text = defaultModel ?? "請在客戶端選擇";
                ShowReady();
                break;
            case "desktop-connection":
                if (update.connected)
                    ShowReady();
                else
                    SetStatus("DuMate 未連線", "請開啟 DuMate 並重新登入。若切換了帳號，請先停止，再啟動代理。", Red);
                break;
            case "error":
                lastError = update.message;
                if (!String.IsNullOrWhiteSpace(update.code))
                    lastError += Environment.NewLine + "診斷代碼  " + update.code;
                SetStatus("啟動失敗", lastError, Red);
                break;
        }
    }

    private void ShowReady()
    {
        SetStatus("代理已就緒", builtinCatalog
            ? "桌面模型資料不完整，目前使用內建清單。各模型仍以帳號實際可用為準。"
            : "可以把下方的網址、金鑰和模型填到這台電腦的客戶端。", Green);
    }

    private void StopProxy()
    {
        var process = worker;
        if (process == null || stopping) return;
        stopping = true;
        SetStatus("正在停止", "正在關閉本機端口，進行中的請求會中止。", Blue);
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
                    SetStatus("停止失敗", "請回到這個視窗，再按一次停止代理。", Red);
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
        modelBox.Text = "啟動後顯示";
        if (quitRequested)
        {
            Close();
            return;
        }
        if (requested)
            SetStatus("代理已停止", "本機端口已關閉。再次按啟動代理即可使用。", Muted);
        else if (lastError != null)
            SetStatus("啟動失敗", lastError, Red);
        else
            SetStatus("代理已結束", "如果仍要使用，請再按啟動代理。" + Environment.NewLine + "診斷代碼  BACKEND_EXIT", Red);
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
        var proposed = temporaryKey ?? GenerateProxyKey();
        keyFile = null;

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

        temporaryKey = proposed;
        proxyKey = proposed;
    }

    private void CopyKey()
    {
        if (proxyKey != null)
            CopyValue(proxyKey, "已複製 API Key。請貼到客戶端的 API Key 欄位。");
    }

    private void CopyValue(string value, string message)
    {
        try { Clipboard.SetText(value); feedbackLabel.Text = message; }
        catch (ExternalException) { feedbackLabel.Text = "剪貼簿暫時無法使用，請再按一次。"; }
    }

    private void OpenKeyFolder()
    {
        if (keyFile == null) return;
        try { Process.Start(Path.GetDirectoryName(keyFile)); }
        catch (Win32Exception) { feedbackLabel.Text = "請在檔案總管開啟面板顯示的金鑰位置。"; }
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
        tray.ShowBalloonTip(3000, "DuMate Proxy 仍在背景運行", "點右下角系統匣的圖示可回到視窗，或按右鍵直接停止。", ToolTipIcon.Info);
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
