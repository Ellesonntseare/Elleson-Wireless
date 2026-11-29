using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace EllesonWireless;

static class Theme
{
    public static readonly Color Background = Color.FromArgb(16, 21, 31);
    public static readonly Color Card = Color.FromArgb(24, 33, 47);
    public static readonly Color Field = Color.FromArgb(33, 46, 63);
    public static readonly Color Screen = Color.FromArgb(9, 14, 23);
    public static readonly Color Text = Color.FromArgb(239, 246, 255);
    public static readonly Color Muted = Color.FromArgb(162, 180, 201);
    public static readonly Color Online = Color.FromArgb(126, 229, 197);
    public static readonly Color Attention = Color.FromArgb(255, 208, 139);
    public static Font Font(float size, FontStyle style = FontStyle.Regular) => new("Segoe UI", size, style);

    public static Label Label(string text, float size = 10, Color? color = null)
        => new() { Text = text, Font = Font(size), ForeColor = color ?? Text, AutoSize = true, Margin = new(0, 0, 0, 5) };

    public static Button Button(string text, Action action, bool primary = false)
    {
        var button = new Button
        {
            AutoSize = true, MinimumSize = new(0, 32), FlatStyle = FlatStyle.Flat, Text = text,
            ForeColor = primary ? Background : Text, BackColor = primary ? Online : Field,
            Padding = new Padding(8, 0, 8, 0), Margin = new Padding(0, 0, 6, 0),
            Cursor = Cursors.Hand, UseVisualStyleBackColor = false
        };
        button.FlatAppearance.BorderSize = 0;
        button.Click += (_, _) => action();
        return button;
    }

    public static FlowLayoutPanel Row() => new()
    {
        Dock = DockStyle.Fill, AutoSize = true, WrapContents = true, Margin = Padding.Empty,
        Padding = Padding.Empty
    };
}

sealed class PhoneSurface : Control
{
    Bitmap? frame;
    Point? mouseDown;
    DateTime pressed;
    public DisplaySize? Display { get; set; }
    public string Placeholder { get; set; } = "Waiting for phone";
    public Action<string[]>? Send { get; set; }
    public bool HasFrame => frame != null;

    public PhoneSurface()
    {
        BackColor = Theme.Screen;
        ForeColor = Theme.Muted;
        Dock = DockStyle.Fill;
        Margin = new Padding(0, 10, 0, 10);
        TabStop = true;
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.Selectable |
            ControlStyles.ResizeRedraw | ControlStyles.AllPaintingInWmPaint, true);
    }

    public void SetFrame(Bitmap? next)
    {
        frame?.Dispose();
        frame = next;
        Cursor = next == null ? Cursors.Default : Cursors.Cross;
        Invalidate();
    }

    public void SetVideo(byte[] bytes, int width, int height)
    {
        if (frame == null || frame.Width != width || frame.Height != height || frame.PixelFormat != PixelFormat.Format24bppRgb)
            SetFrame(new Bitmap(width, height, PixelFormat.Format24bppRgb));
        var pixels = frame!.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.WriteOnly, frame.PixelFormat);
        try { Marshal.Copy(bytes, 0, pixels.Scan0, width * height * 3); }
        finally { frame.UnlockBits(pixels); }
        Invalidate();
    }

    Rectangle VideoBounds()
    {
        if (frame == null || Width <= 0 || Height <= 0) return Rectangle.Empty;
        double scale = Math.Min(Width / (double)frame.Width, Height / (double)frame.Height);
        var width = Math.Max(1, (int)(frame.Width * scale));
        var height = Math.Max(1, (int)(frame.Height * scale));
        return new((Width - width) / 2, (Height - height) / 2, width, height);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        if (frame != null)
        {
            e.Graphics.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.Bilinear;
            e.Graphics.DrawImage(frame, VideoBounds());
        }
        else
        {
            TextRenderer.DrawText(e.Graphics, Placeholder, Font, ClientRectangle, ForeColor,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.WordBreak);
        }
        if (Focused)
        {
            using var border = new Pen(Theme.Online);
            e.Graphics.DrawRectangle(border, 0, 0, Width - 1, Height - 1);
        }
    }

    Point? ToPhone(Point point, bool clamp)
    {
        var bounds = VideoBounds();
        if (Display is not { } display || bounds.IsEmpty || (!clamp && !bounds.Contains(point))) return null;
        return new(Math.Clamp((int)((point.X - bounds.Left) * display.Width / (double)bounds.Width), 0, display.Width - 1),
            Math.Clamp((int)((point.Y - bounds.Top) * display.Height / (double)bounds.Height), 0, display.Height - 1));
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        Focus();
        if (e.Button == MouseButtons.Left && ToPhone(e.Location, false) is { } point)
        {
            mouseDown = point;
            pressed = DateTime.UtcNow;
            Capture = true;
        }
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (e.Button != MouseButtons.Left || mouseDown is not { } start) return;
        mouseDown = null;
        Capture = false;
        if (ToPhone(e.Location, true) is not { } end) return;
        var duration = (int)Math.Clamp((DateTime.UtcNow - pressed).TotalMilliseconds, 80, 2500);
        var distance = Math.Max(Math.Abs(start.X - end.X), Math.Abs(start.Y - end.Y));
        var swiped = distance > 16;
        if (swiped) duration = Math.Clamp(distance / 5, 85, 210);
        Send?.Invoke(swiped || duration > 410
            ? ["swipe", $"{start.X}", $"{start.Y}", $"{end.X}", $"{end.Y}", $"{duration}"]
            : ["tap", $"{start.X}", $"{start.Y}"]);
    }

    protected override void OnMouseCaptureChanged(EventArgs e)
    {
        base.OnMouseCaptureChanged(e);
        if (!Capture) mouseDown = null;
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);
        if (ToPhone(e.Location, false) is not { } point || Display is not { } display || e.Delta == 0) return;
        var step = Math.Max(1, display.Height / 6) * Math.Sign(e.Delta);
        var end = Math.Clamp(point.Y + step, 0, display.Height - 1);
        Send?.Invoke(["swipe", $"{point.X}", $"{point.Y}", $"{point.X}", $"{end}", "140"]);
    }

    protected override bool IsInputKey(Keys keyData) => (keyData & Keys.KeyCode) is
        Keys.Left or Keys.Right or Keys.Up or Keys.Down or Keys.Tab or Keys.Enter or Keys.Escape || base.IsInputKey(keyData);

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        string? code = e.KeyCode switch
        {
            Keys.Back => "DEL", Keys.Delete => "FORWARD_DEL", Keys.Enter => "ENTER", Keys.Escape => "BACK",
            Keys.Left => "DPAD_LEFT", Keys.Right => "DPAD_RIGHT", Keys.Up => "DPAD_UP", Keys.Down => "DPAD_DOWN",
            Keys.Tab => "TAB", Keys.Space => "SPACE", _ => null
        };
        if (code != null)
        {
            e.SuppressKeyPress = true;
            Send?.Invoke(["keyevent", "KEYCODE_" + code]);
        }
    }

    protected override void OnKeyPress(KeyPressEventArgs e)
    {
        base.OnKeyPress(e);
        // ADB input text is ASCII. Quote the remote shell argument as well as the Windows argument.
        if (e.KeyChar is >= '!' and <= '~')
        {
            Send?.Invoke(["text", "'" + e.KeyChar.ToString().Replace("'", "'\\''") + "'"]);
            e.Handled = true;
        }
    }

    protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); Invalidate(); }
    protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); Invalidate(); }

    protected override void Dispose(bool disposing)
    {
        if (disposing) frame?.Dispose();
        base.Dispose(disposing);
    }
}

sealed class PhoneCard : UserControl
{
    readonly Label state = Theme.Label("Needs pairing", 10, Theme.Attention);
    readonly Label details = Theme.Label("", 9, Theme.Muted);
    readonly Label feedback = Theme.Label("", 9, Theme.Attention);
    readonly Button usbButton, devButton, streamButton;
    readonly FlowLayoutPanel navigation;
    readonly PhoneSurface surface = new();
    readonly Action<string[]> input;
    public bool HasFrame => surface.HasFrame;

    [DllImport("user32.dll")] static extern IntPtr SetParent(IntPtr child, IntPtr parent);
    [DllImport("user32.dll")] static extern IntPtr GetParent(IntPtr child);
    [DllImport("user32.dll", EntryPoint="GetWindowLongW")] static extern int Style(IntPtr child, int index);
    [DllImport("user32.dll", EntryPoint="SetWindowLongW")] static extern int SetStyle(IntPtr child, int index, int value);
    [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr child, IntPtr after, int x, int y, int w, int h, uint flags);
    IntPtr embedded;
    Size embeddedSize;

    public void ClearMirror() { embedded = IntPtr.Zero; embeddedSize = Size.Empty; }

    public bool AttachMirror(System.Diagnostics.Process process)
    {
        if (embedded == IntPtr.Zero)
        {
            process.Refresh();
            var child = process.MainWindowHandle;
            if (child == IntPtr.Zero) return false;
            var style = Style(child, -16);
            SetStyle(child, -16, (style & ~unchecked((int)0x80CF0000)) | 0x40000000);
            SetParent(child, surface.Handle);
            if (GetParent(child) != surface.Handle) return false;
            embedded = child;
        }
        if (embeddedSize != surface.ClientSize)
        {
            var size = surface.ClientSize;
            if (SetWindowPos(embedded, IntPtr.Zero, 0, 0, size.Width, size.Height, 0x70))
                embeddedSize = size;
        }
        return true;
    }

    public PhoneCard(string name, string vendor, Action pair, Action usb, Action settings, Action video, Action<string[]> input)
    {
        this.input = input;
        Dock = DockStyle.Fill;
        BackColor = Theme.Card;
        Padding = new(16);
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 7, Margin = Padding.Empty };
        for (int i = 0; i < 3; i++) layout.RowStyles.Add(new(SizeType.AutoSize));
        layout.RowStyles.Add(new(SizeType.Percent, 100));
        for (int i = 0; i < 3; i++) layout.RowStyles.Add(new(SizeType.AutoSize));

        var heading = Theme.Label(name, 18);
        heading.Font = Theme.Font(18, FontStyle.Bold);
        heading.AccessibleDescription = vendor;
        layout.Controls.Add(heading, 0, 0);
        layout.Controls.Add(state, 0, 1);
        layout.Controls.Add(details, 0, 2);
        surface.AccessibleName = name + " control surface";
        surface.Send = input;
        layout.Controls.Add(surface, 0, 3);

        navigation = Theme.Row();
        navigation.Controls.AddRange([
            KeyButton("Back", "BACK"), KeyButton("Home", "HOME"), KeyButton("Recents", "APP_SWITCH"),
            KeyButton("Wake", "WAKEUP")
        ]);
        layout.Controls.Add(navigation, 0, 4);

        var actions = Theme.Row();
        actions.Margin = new(0, 8, 0, 0);
        usbButton = Theme.Button("USB setup", usb);
        devButton = Theme.Button("Developer options", settings);
        streamButton = Theme.Button("Pause view", video);
        actions.Controls.AddRange([Theme.Button("Pair / Connect", pair, primary: true), usbButton, devButton, streamButton]);
        layout.Controls.Add(actions, 0, 5);
        feedback.MaximumSize = new(410, 0);
        feedback.Margin = new(0, 7, 0, 0);
        layout.Controls.Add(feedback, 0, 6);
        Controls.Add(layout);
    }

    Button KeyButton(string text, string key) => Theme.Button(text, () => input(["keyevent", "KEYCODE_" + key]));

    public void UpdateState(string connection, string description, bool online, bool usbAvailable, bool usbMode, bool paused,
        DisplaySize? display, string placeholder)
    {
        state.Text = connection;
        state.ForeColor = online ? Theme.Online : Theme.Attention;
        details.Text = description;
        usbButton.Enabled = usbAvailable || usbMode;
        usbButton.Text = usbMode ? "End USB setup" : "USB setup";
        devButton.Visible = usbMode;
        devButton.Enabled = online;
        streamButton.Enabled = online;
        streamButton.Text = paused ? "Resume view" : "Pause view";
        navigation.Enabled = online;
        surface.Display = display;
        if (surface.Placeholder != placeholder)
        {
            surface.Placeholder = placeholder;
            if (!surface.HasFrame) surface.Invalidate();
        }
    }

    public void ShowFrame(Bitmap? frame) => surface.SetFrame(frame);
    public void ShowVideo(byte[] bytes, int width, int height) => surface.SetVideo(bytes, width, height);
    public void SetFeedback(string message) => feedback.Text = message;
}
