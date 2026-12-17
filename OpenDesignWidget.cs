using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Win32;

internal static class Program
{
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SetCurrentProcessExplicitAppUserModelID(string appId);

    [STAThread]
    private static void Main()
    {
        bool firstInstance;
        using (var instance = new Mutex(true, @"Local\OpenDesignBalanceWidget", out firstInstance))
        {
            if (!firstInstance) return;
            SetCurrentProcessExplicitAppUserModelID("OpenDesignBalanceWidget.Desktop");
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new BalanceWidget());
        }
    }
}

public sealed class QuotaWindow
{
    public double percent { get; set; }
    public string resetsAt { get; set; }
}

public sealed class QuotaSnapshot
{
    public bool ok { get; set; }
    public string code { get; set; }
    public string message { get; set; }
    public string balance { get; set; }
    public QuotaWindow fiveHour { get; set; }
    public QuotaWindow weekly { get; set; }
    public string note { get; set; }
    public long fetchedAt { get; set; }
}

public sealed class WidgetSettings
{
    public const int DefaultBalanceFontSize = 40;

    public WidgetSettings() { Pinned = true; Zoom = 100; BalanceFontSize = DefaultBalanceFontSize; }
    public int X { get; set; }
    public int Y { get; set; }
    public bool HasPosition { get; set; }
    public bool Pinned { get; set; }
    public int Zoom { get; set; }
    public int BalanceFontSize { get; set; }
}

internal static class LoginStartup
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string Name = "OpenDesignBalanceWidget";
    internal static readonly string AppDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), Name);
    private static readonly string InstalledPath = Path.Combine(AppDirectory, "OpenDesignWidget.exe");
    private static readonly string Command = "\"" + InstalledPath + "\"";

    internal static bool IsEnabled()
    {
        using (var key = Registry.CurrentUser.OpenSubKey(RunKey))
            return key != null && String.Equals(key.GetValue(Name) as string, Command, StringComparison.OrdinalIgnoreCase);
    }

    internal static void SetEnabled(bool enabled)
    {
        using (var key = Registry.CurrentUser.CreateSubKey(RunKey))
        {
            if (!enabled)
            {
                key.DeleteValue(Name, false);
                return;
            }

            if (!String.Equals(Application.ExecutablePath, InstalledPath, StringComparison.OrdinalIgnoreCase))
            {
                Directory.CreateDirectory(AppDirectory);
                File.Copy(Application.ExecutablePath, InstalledPath, true);
            }
            key.SetValue(Name, Command, RegistryValueKind.String);
        }
    }
}

internal static class DshBilling
{
    private const string ExeName = "DeepSeek Harness.exe";

    internal static string FindHarness()
    {
        foreach (var hive in new[] { Registry.CurrentUser, Registry.LocalMachine })
        {
            foreach (var path in new[] { @"Software\Microsoft\Windows\CurrentVersion\Uninstall", @"Software\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall" })
            {
                using (var uninstall = hive.OpenSubKey(path))
                {
                    if (uninstall == null) continue;
                    foreach (string name in uninstall.GetSubKeyNames())
                    {
                        using (var entry = uninstall.OpenSubKey(name))
                        {
                            if (entry == null || !String.Equals(entry.GetValue("DisplayName") as string, "DeepSeek Harness", StringComparison.OrdinalIgnoreCase)) continue;
                            string directory = entry.GetValue("InstallLocation") as string;
                            if (String.IsNullOrWhiteSpace(directory)) continue;
                            string exe = Path.Combine(directory.Trim('"'), ExeName);
                            if (File.Exists(exe)) return exe;
                        }
                    }
                }
            }
        }

        foreach (string directory in new[] {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "DeepSeek Harness"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "DeepSeek Harness") })
        {
            string exe = Path.Combine(directory, ExeName);
            if (File.Exists(exe)) return exe;
        }
        return null;
    }

    internal static async Task<QuotaSnapshot> FetchAsync(CancellationToken cancellation)
    {
        string executable = FindHarness();
        if (executable == null) return new QuotaSnapshot { code = "dependencies", message = "未找到 DeepSeek Harness 桌面版" };

        string worker;
        using (Stream stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("OpenDesignWidget.Data"))
        using (var reader = new StreamReader(stream, Encoding.UTF8)) worker = reader.ReadToEnd();

        var start = new ProcessStartInfo(executable, "--expose-internals --input-type=module -")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = Path.GetDirectoryName(executable)
        };
        start.EnvironmentVariables["ELECTRON_RUN_AS_NODE"] = "1";
        start.EnvironmentVariables.Remove("NODE_OPTIONS");
        using (Process child = Process.Start(start))
        using (cancellation.Register(() => Stop(child)))
        {
            Task<string> output = child.StandardOutput.ReadToEndAsync();
            Task drainErrors = child.StandardError.BaseStream.CopyToAsync(Stream.Null);
            byte[] code = new UTF8Encoding(false).GetBytes(worker);
            await child.StandardInput.BaseStream.WriteAsync(code, 0, code.Length).ConfigureAwait(false);
            child.StandardInput.Close();

            Task response = Task.WhenAll(output, drainErrors);
            if (await Task.WhenAny(response, Task.Delay(TimeSpan.FromSeconds(24), cancellation)).ConfigureAwait(false) != response)
            {
                Stop(child);
                await response.ConfigureAwait(false);
                cancellation.ThrowIfCancellationRequested();
                return new QuotaSnapshot { code = "unavailable", message = "余额查询超时 · 点击刷新重试" };
            }

            await response.ConfigureAwait(false);
            cancellation.ThrowIfCancellationRequested();
            return new JavaScriptSerializer { MaxJsonLength = 16384 }.Deserialize<QuotaSnapshot>(output.Result);
        }
    }

    private static void Stop(Process child)
    {
        try { if (!child.HasExited) child.Kill(); }
        catch (InvalidOperationException) { }
        catch (System.ComponentModel.Win32Exception) { }
    }
}

internal sealed class WidgetLabel : Label
{
    internal float Zoom = 1;

    protected override void OnPaint(PaintEventArgs args)
    {
        var g = args.Graphics;
        g.ScaleTransform(Zoom, Zoom);
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        using (var brush = new SolidBrush(ForeColor))
        using (var layout = new StringFormat { LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap,
            Trimming = StringTrimming.EllipsisCharacter, Alignment = TextAlign == ContentAlignment.MiddleRight ? StringAlignment.Far : StringAlignment.Near })
        {
            g.DrawString(Text, Font, brush, new RectangleF(0, 0, Width / Zoom, Height / Zoom), layout);
        }
        g.ResetTransform();
    }
}

internal sealed class BalanceWidget : Form
{
    private const int LayoutWidth = 368, LayoutHeight = 258;
    private const int DpiChangedMessage = 0x02E0;
    private const int MinimumZoom = 80, MaximumZoom = 200;
    private const int RefreshIntervalMs = 60000;

    [DllImport("user32.dll")]
    private static extern int GetDpiForWindow(IntPtr hwnd);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left, Top, Right, Bottom; }

    private static readonly Color Background = Color.FromArgb(21, 25, 39);
    private static readonly Color Line = Color.FromArgb(48, 55, 79);
    private static readonly Color Muted = Color.FromArgb(165, 177, 203);
    private static readonly Color Bright = Color.FromArgb(242, 245, 255);
    private static readonly Color Violet = Color.FromArgb(164, 148, 255);
    private static readonly Color Mint = Color.FromArgb(96, 220, 188);
    private static readonly Color Amber = Color.FromArgb(255, 196, 116);
    private static readonly Font Small = new Font("Microsoft YaHei UI", 13, FontStyle.Regular, GraphicsUnit.Pixel);
    private static readonly Font Regular = new Font("Microsoft YaHei UI", 15, FontStyle.Regular, GraphicsUnit.Pixel);
    private static readonly Font Strong = new Font("Segoe UI", 17, FontStyle.Bold, GraphicsUnit.Pixel);
    private static readonly SortedDictionary<int, Font[]> BalanceFonts = new SortedDictionary<int, Font[]>
    {
        { 34, CreateBalanceFonts(34, 25, 18) },
        { WidgetSettings.DefaultBalanceFontSize, CreateBalanceFonts(40, 30, 22) },
        { 46, CreateBalanceFonts(46, 34, 23) }
    };
    private static readonly string DefaultSettingsPath = Path.Combine(LoginStartup.AppDirectory, "window.json");

    private readonly ToolTip tips = new ToolTip { AutoPopDelay = 10000, InitialDelay = 400, ReshowDelay = 150 };
    private readonly System.Windows.Forms.Timer clock = new System.Windows.Forms.Timer { Interval = 10000 };
    private readonly System.Windows.Forms.Timer refreshTimer = new System.Windows.Forms.Timer { Interval = RefreshIntervalMs };
    private readonly CancellationTokenSource lifetime = new CancellationTokenSource();
    private readonly Label money, fivePercent, weekPercent, fiveReset, weekReset, status;
    private readonly Button pin, refresh;
    private readonly ToolStripMenuItem pinItem;
    private readonly ToolStripMenuItem startupItem;
    private readonly NotifyIcon tray;
    private readonly WidgetSettings settings;
    private readonly string settingsPath;
    private readonly Dictionary<Control, Rectangle> layout = new Dictionary<Control, Rectangle>();
    private readonly List<ToolStripMenuItem> zoomOptions = new List<ToolStripMenuItem>();
    private readonly Image emblem;
    private QuotaSnapshot displayed;
    private bool refreshing, dragged;
    private Control dragControl;
    private Point moveFrom, moveScreen, resizeFrom;
    private int resizeFromZoom;
    private bool resizing;
    private int dpi = 96;
    private float scale = 1;

    internal BalanceWidget(string settingsFile = null)
    {
        settingsPath = settingsFile ?? DefaultSettingsPath;
        settings = LoadSettings(settingsPath);
        Text = "OpenDesign 余额";
        AutoScaleMode = AutoScaleMode.None;
        ClientSize = new Size(LayoutWidth, LayoutHeight);
        BackColor = Background;
        ForeColor = Bright;
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        TopMost = settings.Pinned;
        DoubleBuffered = true;
        Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
        using (Stream source = Assembly.GetExecutingAssembly().GetManifestResourceStream("OpenDesignWidget.Emblem"))
        {
            if (source == null) emblem = Icon.ToBitmap();
            else using (var original = Image.FromStream(source)) emblem = new Bitmap(original);
        }
        KeyPreview = true;

        var screen = Screen.FromPoint(Cursor.Position).WorkingArea;
        var corner = new Point(screen.Right - Width - 24, screen.Bottom - Height - 24);
        Location = settings.HasPosition ? new Point(settings.X, settings.Y) : corner;

        AddLabel("OpenDesign", 56, 14, 174, 30, Strong, Bright);
        AddLabel("API 钱包余额", 21, 53, 237, 25, Regular, Muted);
        money = AddLabel("—", 18, 77, 332, 58, BalanceFonts[settings.BalanceFontSize][0], Bright);

        AddLabel("5h 已用", 21, 146, 75, 25, Regular, Bright);
        fiveReset = AddLabel("", 101, 146, 169, 25, Small, Muted);
        fivePercent = AddLabel("—", 273, 146, 77, 25, Strong, Bright, ContentAlignment.MiddleRight);
        AddLabel("7 天已用", 21, 184, 75, 25, Regular, Bright);
        weekReset = AddLabel("", 101, 184, 169, 25, Small, Muted);
        weekPercent = AddLabel("—", 273, 184, 77, 25, Strong, Bright, ContentAlignment.MiddleRight);
        status = AddLabel("正在读取余额…", 34, 223, 293, 24, Small, Muted);
        AddResizeGrip();

        pin = AddButton(247, 'p', "切换置顶", TogglePin);
        refresh = AddButton(281, 'r', "立即刷新", () => { var unused = RefreshAsync(); });
        AddButton(315, 'x', "关闭浮窗", Close);
        var menu = new ContextMenuStrip();
        menu.Items.Add("显示浮窗", null, (sender, args) => Activate());
        menu.Items.Add("立即刷新", null, (sender, args) => { var unused = RefreshAsync(); });
        pinItem = new ToolStripMenuItem("始终置顶", null, (sender, args) => TogglePin());
        menu.Items.Add(pinItem);
        startupItem = new ToolStripMenuItem("登录 Windows 时启动", null, (sender, args) => ToggleStartup());
        menu.Items.Add(startupItem);
        menu.Opening += (sender, args) => startupItem.Checked = LoginStartup.IsEnabled();
        var sizeMenu = new ToolStripMenuItem("显示大小");
        foreach (int percent in new[] { 100, 125, 150 })
        {
            var option = new ToolStripMenuItem(percent + "%") { Tag = percent, Checked = settings.Zoom == percent };
            option.Click += (sender, args) => ChangeZoom((int)((ToolStripMenuItem)sender).Tag);
            zoomOptions.Add(option);
            sizeMenu.DropDownItems.Add(option);
        }
        menu.Items.Add(sizeMenu);
        var balanceFontMenu = new ToolStripMenuItem("余额字号");
        foreach (int size in BalanceFonts.Keys)
        {
            var option = new ToolStripMenuItem(size + (size == WidgetSettings.DefaultBalanceFontSize ? "（默认）" : ""))
                { Tag = size, Checked = settings.BalanceFontSize == size };
            option.Click += (sender, args) =>
            {
                settings.BalanceFontSize = (int)((ToolStripMenuItem)sender).Tag;
                foreach (ToolStripMenuItem choice in balanceFontMenu.DropDownItems)
                    choice.Checked = (int)choice.Tag == settings.BalanceFontSize;
                UpdateBalanceFont();
                SaveSettings();
            };
            balanceFontMenu.DropDownItems.Add(option);
        }
        menu.Items.Add(balanceFontMenu);
        menu.Items.Add("打开 DeepSeek Harness", null, (sender, args) =>
        {
            string app = DshBilling.FindHarness();
            if (app != null) Process.Start(new ProcessStartInfo(app) { UseShellExecute = true });
        });
        menu.Items.Add("关闭浮窗", null, (sender, args) => Close());
        ContextMenuStrip = menu;
        tray = new NotifyIcon { Text = Text, Icon = Icon, ContextMenuStrip = menu, Visible = true };
        tray.DoubleClick += (sender, args) => Activate();
        UpdatePin();

        AttachDrag(this);
        clock.Tick += (sender, args) => UpdateReadouts();
        refreshTimer.Tick += async (sender, args) => await RefreshAsync();
        Load += (sender, args) =>
        {
            dpi = GetDpiForWindow(Handle);
            ApplyLayout();
            Point preferred = settings.HasPosition ? new Point(settings.X, settings.Y) : new Point(screen.Right - Width - 24, screen.Bottom - Height - 24);
            Location = ClampPosition(preferred);
        };
        Shown += async (sender, args) =>
        {
            clock.Start();
            await RefreshAsync();
        };
        FormClosed += (sender, args) => { clock.Dispose(); refreshTimer.Dispose(); lifetime.Cancel(); SaveSettings(); tray.Dispose(); tips.Dispose(); };
        KeyDown += (sender, args) => { if (args.KeyCode == Keys.F5) { args.Handled = true; var unused = RefreshAsync(); } };
    }

    private Label AddLabel(string text, int x, int y, int w, int h, Font font, Color color, ContentAlignment align = ContentAlignment.MiddleLeft)
    {
        var label = new WidgetLabel { Text = text, Font = font, ForeColor = color, BackColor = Color.Transparent,
            TextAlign = align, Bounds = new Rectangle(x, y, w, h) };
        label.UseMnemonic = false;
        AttachDrag(label);
        Controls.Add(label);
        layout.Add(label, label.Bounds);
        return label;
    }

    private Button AddButton(int x, char symbol, string label, Action action)
    {
        var button = new Button { Bounds = new Rectangle(x, 14, 28, 28), FlatStyle = FlatStyle.Flat,
            BackColor = Background, ForeColor = Muted, Cursor = Cursors.Hand, AccessibleName = label, UseVisualStyleBackColor = false };
        button.FlatAppearance.BorderSize = 0;
        button.FlatAppearance.MouseOverBackColor = Line;
        button.FlatAppearance.MouseDownBackColor = Color.FromArgb(64, 67, 104);
        button.Paint += (sender, args) =>
        {
            args.Graphics.ScaleTransform(scale, scale);
            DrawGlyph(args.Graphics, symbol, symbol == 'p' && TopMost ? Violet : button.Enabled ? Muted : Line);
            args.Graphics.ResetTransform();
        };
        button.Click += (sender, args) => action();
        tips.SetToolTip(button, label);
        Controls.Add(button);
        layout.Add(button, button.Bounds);
        return button;
    }

    private void AddResizeGrip()
    {
        var grip = new Panel { Bounds = new Rectangle(333, 225, 31, 30), Cursor = Cursors.SizeNWSE, AccessibleName = "拖动调整浮窗大小" };
        grip.Paint += (sender, args) =>
        {
            var g = args.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.ScaleTransform(scale, scale);
            using (var pen = new Pen(resizing ? Violet : Muted, 1.4f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
            {
                g.DrawLine(pen, 8, 22, 22, 8);
                g.DrawLine(pen, 14, 22, 22, 14);
                g.DrawLine(pen, 20, 22, 22, 20);
            }
            g.ResetTransform();
        };
        grip.MouseDown += (sender, args) =>
        {
            if (args.Button != MouseButtons.Left) return;
            resizing = true;
            resizeFrom = Cursor.Position;
            resizeFromZoom = settings.Zoom;
            grip.Capture = true;
            grip.Invalidate();
        };
        grip.MouseMove += (sender, args) =>
        {
            if (!resizing || !grip.Capture) return;
            Point pointer = Cursor.Position;
            int zoom = ResizeZoom(resizeFromZoom, dpi, pointer.X - resizeFrom.X, pointer.Y - resizeFrom.Y);
            if (zoom != settings.Zoom) ChangeZoom(zoom, false);
        };
        grip.MouseUp += (sender, args) => { if (args.Button == MouseButtons.Left) FinishResize(grip); };
        grip.MouseCaptureChanged += (sender, args) => { if (!grip.Capture) FinishResize(grip); };
        tips.SetToolTip(grip, "按住右下角拖动，调整浮窗大小");
        Controls.Add(grip);
        layout.Add(grip, grip.Bounds);
    }

    private static int ResizeZoom(int initial, int currentDpi, int dx, int dy)
    {
        double horizontal = (double)dx / LayoutWidth, vertical = (double)dy / LayoutHeight;
        double delta = Math.Abs(horizontal) >= Math.Abs(vertical) ? horizontal : vertical;
        return LimitZoom(initial + (int)Math.Round(delta * 9600 / Math.Max(96, currentDpi)));
    }

    private static int LimitZoom(int percent) { return Math.Max(MinimumZoom, Math.Min(MaximumZoom, percent)); }

    private void FinishResize(Control grip)
    {
        if (!resizing) return;
        resizing = false;
        grip.Capture = false;
        grip.Invalidate();
        Location = ClampPosition(Location);
        SaveSettings();
    }

    private void ChangeZoom(int zoom, bool save = true)
    {
        settings.Zoom = LimitZoom(zoom);
        foreach (var option in zoomOptions) option.Checked = (int)option.Tag == settings.Zoom;
        ApplyLayout();
        if (!save) return;
        Location = ClampPosition(Location);
        SaveSettings();
    }

    private void ApplyLayout()
    {
        scale = (dpi > 0 ? dpi : 96) * settings.Zoom / 9600f;
        SuspendLayout();
        ClientSize = new Size(ScalePixel(LayoutWidth), ScalePixel(LayoutHeight));
        foreach (var entry in layout)
        {
            Rectangle r = entry.Value;
            var label = entry.Key as WidgetLabel;
            if (label != null) label.Zoom = scale;
            entry.Key.Bounds = new Rectangle(ScalePixel(r.X), ScalePixel(r.Y), ScalePixel(r.Width), ScalePixel(r.Height));
        }
        using (var outline = Rounded(new RectangleF(0, 0, Width, Height), 19 * scale)) Region = new Region(outline);
        ResumeLayout();
        Invalidate(true);
    }

    private int ScalePixel(int logical) { return (int)Math.Round(logical * scale); }

    protected override void WndProc(ref Message message)
    {
        if (message.Msg == DpiChangedMessage && settings != null && IsHandleCreated)
        {
            dpi = (int)(message.WParam.ToInt64() & 0xFFFF);
            var suggested = (NativeRect)Marshal.PtrToStructure(message.LParam, typeof(NativeRect));
            ApplyLayout();
            if (dragControl == null && !resizing) Location = ClampPosition(new Point(suggested.Left, suggested.Top));
            message.Result = IntPtr.Zero;
            return;
        }
        base.WndProc(ref message);
    }

    private void AttachDrag(Control control)
    {
        control.MouseDown += (sender, args) =>
        {
            if (args.Button != MouseButtons.Left) return;
            dragControl = control;
            dragged = false;
            moveFrom = Location;
            moveScreen = Cursor.Position;
            control.Capture = true;
        };
        control.MouseMove += (sender, args) =>
        {
            if (dragControl != control || !control.Capture) return;
            Point pointer = Cursor.Position;
            int dx = pointer.X - moveScreen.X, dy = pointer.Y - moveScreen.Y;
            if (!dragged && Math.Abs(dx) < 3 && Math.Abs(dy) < 3) return;
            dragged = true;
            Location = new Point(moveFrom.X + dx, moveFrom.Y + dy);
        };
        control.MouseUp += (sender, args) => { if (args.Button == MouseButtons.Left) FinishDrag(control); };
        control.MouseCaptureChanged += (sender, args) => { if (!control.Capture) FinishDrag(control); };
    }

    private void FinishDrag(Control control)
    {
        if (dragControl != control) return;
        dragControl = null;
        control.Capture = false;
        if (!dragged) return;
        Location = ClampPosition(Location);
        SaveSettings();
    }

    private Point ClampPosition(Point point)
    {
        Rectangle area = Screen.FromRectangle(new Rectangle(point, Size)).WorkingArea;
        return new Point(Math.Max(area.Left, Math.Min(point.X, area.Right - Width)), Math.Max(area.Top, Math.Min(point.Y, area.Bottom - Height)));
    }

    private void TogglePin()
    {
        TopMost = !TopMost;
        SaveSettings();
        UpdatePin();
    }

    private void ToggleStartup()
    {
        try
        {
            LoginStartup.SetEnabled(!LoginStartup.IsEnabled());
            startupItem.Checked = LoginStartup.IsEnabled();
        }
        catch (Exception error)
        {
            if (!(error is IOException || error is UnauthorizedAccessException || error is System.Security.SecurityException)) throw;
            MessageBox.Show(this, "未能更新登录自启动设置。", Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private void UpdatePin()
    {
        pinItem.Checked = TopMost;
        tips.SetToolTip(pin, TopMost ? "取消置顶" : "保持置顶");
        pin.Invalidate();
    }

    private async Task RefreshAsync()
    {
        if (refreshing || IsDisposed) return;
        refreshing = true;
        refreshTimer.Stop();
        refreshTimer.Start();
        refresh.Enabled = false;
        status.Text = "正在刷新…";
        status.ForeColor = Muted;
        status.Tag = Violet;
        tips.SetToolTip(status, "");
        Invalidate();
        try
        {
            QuotaSnapshot reply;
            try { reply = await Task.Run(() => DshBilling.FetchAsync(lifetime.Token)); }
            catch (OperationCanceledException) { return; }
            catch { reply = null; }
            if (IsDisposed || lifetime.IsCancellationRequested) return;
            if (reply != null && reply.ok && reply.fetchedAt > 0)
            {
                displayed = reply;
                DateTimeOffset time = DateTimeOffset.FromUnixTimeMilliseconds(reply.fetchedAt).ToLocalTime();
                status.Text = "更新于 " + time.ToString("HH:mm:ss") + (String.IsNullOrEmpty(reply.note) ? "" : "  ·  " + reply.note);
                status.Tag = String.IsNullOrEmpty(reply.note) ? Mint : Amber;
                tips.SetToolTip(status, status.Text);
            }
            else
            {
                string detail = reply == null ? "刷新失败，请检查 DSH 和网络" : reply.message;
                if (reply != null && reply.code != "unavailable") displayed = null;
                status.Text = displayed == null ? detail : "刷新失败  ·  保留上次读数";
                status.Tag = Amber;
                if (displayed != null) detail += "。上次更新于 " + DateTimeOffset.FromUnixTimeMilliseconds(displayed.fetchedAt).ToLocalTime().ToString("HH:mm:ss");
                tips.SetToolTip(status, detail);
            }
            UpdateReadouts();
        }
        finally
        {
            refreshing = false;
            if (!IsDisposed) refresh.Enabled = true;
        }
    }

    private void UpdateReadouts()
    {
        string balance = displayed == null ? null : displayed.balance;
        money.Text = balance ?? "—";
        UpdateBalanceFont();
        SetWindow(fivePercent, fiveReset, displayed == null ? null : displayed.fiveHour);
        SetWindow(weekPercent, weekReset, displayed == null ? null : displayed.weekly);
        Invalidate();
    }

    private static Font[] CreateBalanceFonts(params int[] sizes)
    {
        return Array.ConvertAll(sizes, size => new Font("Segoe UI Semibold", size, FontStyle.Regular, GraphicsUnit.Pixel));
    }

    private void UpdateBalanceFont()
    {
        // Reserve smaller variants for long amounts so they fit within the balance row.
        int variant = money.Text.Length <= 11 ? 0 : money.Text.Length <= 18 ? 1 : 2;
        money.Font = BalanceFonts[settings.BalanceFontSize][variant];
    }

    private void SetWindow(Label percent, Label reset, QuotaWindow quota)
    {
        percent.Text = quota == null ? "—" : quota.percent.ToString("0.#", CultureInfo.InvariantCulture) + "%";
        DateTimeOffset time;
        if (quota == null || !DateTimeOffset.TryParse(quota.resetsAt, CultureInfo.InvariantCulture, DateTimeStyles.None, out time))
        {
            reset.Text = "";
            tips.SetToolTip(reset, "");
            return;
        }
        TimeSpan remaining = time - DateTimeOffset.Now;
        reset.Text = remaining.TotalSeconds <= 0 ? "已到重置时间" : FormatRemaining(remaining) + "后重置";
        tips.SetToolTip(reset, "重置时间  " + time.ToLocalTime().ToString("yyyy/MM/dd HH:mm:ss"));
    }

    private static string FormatRemaining(TimeSpan remaining)
    {
        int minutes = Math.Max(1, (int)Math.Ceiling(remaining.TotalMinutes));
        if (minutes >= 1440) return (minutes / 1440) + " 天 " + (minutes % 1440 / 60) + " 小时";
        if (minutes >= 60) return (minutes / 60) + " 小时 " + (minutes % 60) + " 分";
        return minutes + " 分钟";
    }

    protected override void OnPaint(PaintEventArgs args)
    {
        base.OnPaint(args);
        var g = args.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.ScaleTransform(scale, scale);
        using (var border = new Pen(Line))
        using (var outline = Rounded(new RectangleF(0.5f, 0.5f, LayoutWidth - 1, LayoutHeight - 1), 19))
        {
            g.DrawPath(border, outline);
            g.DrawLine(border, 21, 138, LayoutWidth - 21, 138);
        }
        var iconBounds = new RectangleF(21, 16, 26, 26);
        GraphicsState original = g.Save();
        using (var mask = Rounded(iconBounds, 6)) g.SetClip(mask);
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.DrawImage(emblem, iconBounds);
        g.Restore(original);
        DrawBar(g, 173, displayed == null ? null : displayed.fiveHour, Violet);
        DrawBar(g, 211, displayed == null ? null : displayed.weekly, Mint);
        using (var indicator = new SolidBrush(status.Tag is Color ? (Color)status.Tag : Violet)) g.FillEllipse(indicator, 22, 232, 6, 6);
        g.ResetTransform();
    }

    private void DrawBar(Graphics g, int y, QuotaWindow quota, Color color)
    {
        int width = LayoutWidth - 42;
        var bounds = new RectangleF(21, y, width, 5);
        using (var bar = Rounded(bounds, 2.5f))
        using (var track = new SolidBrush(Line))
        {
            g.FillPath(track, bar);
            if (quota == null || quota.percent <= 0) return;
            float usedWidth = Math.Max(3f, (float)(width * Math.Min(100, quota.percent) / 100));
            using (var used = Rounded(new RectangleF(bounds.X, bounds.Y, usedWidth, bounds.Height), Math.Min(usedWidth / 2, 2.5f)))
            using (var fill = new SolidBrush(quota.percent >= 90 ? Amber : color)) g.FillPath(fill, used);
        }
    }

    private static void DrawGlyph(Graphics g, char symbol, Color color)
    {
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using (var pen = new Pen(color, 1.55f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
        {
            if (symbol == 'x') { g.DrawLine(pen, 9, 9, 19, 19); g.DrawLine(pen, 19, 9, 9, 19); }
            else if (symbol == 'r')
            {
                g.DrawArc(pen, 8, 8, 12, 12, 22, 292);
                g.DrawLines(pen, new[] { new PointF(20, 7.5f), new PointF(20, 12), new PointF(15.5f, 12) });
            }
            else
            {
                g.DrawLines(pen, new[] { new Point(10, 8), new Point(18, 8), new Point(16, 10), new Point(16, 13),
                    new Point(19, 16), new Point(9, 16), new Point(12, 13), new Point(12, 10), new Point(10, 8) });
                g.DrawLine(pen, 14, 16, 14, 21);
            }
        }
    }

    private static GraphicsPath Rounded(RectangleF r, float radius)
    {
        var path = new GraphicsPath();
        float d = radius * 2;
        path.AddArc(r.Left, r.Top, d, d, 180, 90);
        path.AddArc(r.Right - d, r.Top, d, d, 270, 90);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        path.AddArc(r.Left, r.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing && emblem != null) emblem.Dispose();
    }

    private static WidgetSettings LoadSettings(string path)
    {
        try
        {
            var value = new JavaScriptSerializer().Deserialize<WidgetSettings>(File.ReadAllText(path)) ?? new WidgetSettings();
            value.Zoom = LimitZoom(value.Zoom);
            if (!BalanceFonts.ContainsKey(value.BalanceFontSize)) value.BalanceFontSize = WidgetSettings.DefaultBalanceFontSize;
            return value;
        }
        catch { return new WidgetSettings(); }
    }

    private void SaveSettings()
    {
        settings.X = Left;
        settings.Y = Top;
        settings.HasPosition = true;
        settings.Pinned = TopMost;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(settingsPath));
            string temporary = settingsPath + ".tmp";
            File.WriteAllText(temporary, new JavaScriptSerializer().Serialize(settings), Encoding.UTF8);
            if (File.Exists(settingsPath)) File.Replace(temporary, settingsPath, null);
            else File.Move(temporary, settingsPath);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
