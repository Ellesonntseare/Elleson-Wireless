using System.Text.Json;

namespace EllesonWireless;

sealed record SavedPhone(string Serial, bool Paired);

sealed class Dashboard : Form
{
    sealed class Phone(string name, string model, string vendor)
    {
        public readonly string Name = name;
        public readonly string Model = model;
        public readonly string Vendor = vendor;
        public string Serial = "";
        public bool Paired;
        public bool UsbMode;
        public bool UsbAvailable;
        public bool Paused;
        public bool PairingRequired;
        public bool LinkPending;
        public string? Feedback;
        public ActivePhone? Active;
        public Preview? Preview;
        public System.Diagnostics.Process? Mirror;
        public bool UseFallback;
        public long MirrorStarted;
        public PairWindow? PairWindow;
        public Form? Window;
        public PhoneCard Card = null!;
        public readonly Queue<(ActivePhone Phone, string[] Args)> Input = new();
        public bool Sending;
    }

    readonly AndroidTools tools;
    readonly Phone[] phones = [
        new("Galaxy A24", "SM_A245F", "Samsung"),
        new("Redmi 15", "25062RN2DA", "Xiaomi")
    ];
    readonly CancellationTokenSource lifetime = new();
    readonly System.Windows.Forms.Timer refresh = new() { Interval = 2600 };
    readonly System.Windows.Forms.Timer render = new() { Interval = 20 };
    readonly List<Label> discoveryLabels = [];
    string discoveryMessage = "Looking for paired phones…";
    readonly Dictionary<string, DateTime> attempted = new();
    readonly string settings = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Elleson Wireless", "phones.json");
    readonly string? verification = Environment.GetEnvironmentVariable("ELLESON_VERIFY_FILE");
    readonly bool verifyUsb;
    bool refreshing;
    bool fatalPoll;
    bool shuttingDown;
    bool canClose;
    DateTime verifiedAt;
    List<MdnsService> services = [];

    public Dashboard(AndroidTools tools, bool verifyUsb)
    {
        this.tools = tools;
        this.verifyUsb = verifyUsb;
        Text = $"Elleson Wireless · {phones[0].Name}";
        Font = Theme.Font(10);
        AutoScaleMode = AutoScaleMode.Dpi;
        BackColor = Theme.Background;
        ForeColor = Theme.Text;
        var area = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1200, 900);
        var windowWidth = Math.Max(420, Math.Min(850, area.Width / 2 - 35));
        var windowHeight = Math.Max(500, Math.Min(900, area.Height - 70));
        StartPosition = FormStartPosition.Manual;
        MinimumSize = new(Math.Min(420, windowWidth), Math.Min(500, windowHeight));
        ClientSize = new(windowWidth, windowHeight);
        Location = new(area.Left + 12, area.Top + 20);

        var saved = LoadSettings();
        foreach (var phone in phones)
        {
            if (saved.TryGetValue(phone.Model, out var entry))
            {
                phone.Serial = entry.Serial;
                phone.Paired = entry.Paired;
            }
            phone.UsbMode = verifyUsb;
            phone.Card = new PhoneCard(phone.Name, phone.Vendor, () => ShowPairing(phone), () => ToggleUsb(phone),
                () => _ = OpenDeveloperOptions(phone), () => ToggleVideo(phone), args => EnqueueInput(phone, args));
            phone.Card.Margin = Padding.Empty;
        }
        phones[0].Window = this;
        Controls.Add(BuildPhoneWindowContent(phones[0], phones[1]));

        var other = new Form
        {
            Text = $"Elleson Wireless · {phones[1].Name}",
            Font = Theme.Font(10),
            AutoScaleMode = AutoScaleMode.Dpi,
            BackColor = Theme.Background,
            ForeColor = Theme.Text,
            StartPosition = FormStartPosition.Manual,
            MinimumSize = new(Math.Min(420, windowWidth), Math.Min(500, windowHeight)),
            ClientSize = new(windowWidth, windowHeight),
            Location = new(Math.Min(area.Left + windowWidth + 24, Math.Max(area.Left, area.Right - windowWidth)), area.Top + 20),
            ShowInTaskbar = true
        };
        phones[1].Window = other;
        other.Controls.Add(BuildPhoneWindowContent(phones[1], phones[0]));
        other.FormClosing += (_, e) =>
        {
            if (shuttingDown) return;
            e.Cancel = true;
            other.Hide(); StopMirror(phones[1]); phones[1].Preview?.Dispose(); phones[1].Preview = null;
        };

        refresh.Tick += (_, _) => _ = RefreshPhones();
        render.Tick += (_, _) => PaintLatest();
        Shown += async (_, _) => { render.Start(); refresh.Start(); await RefreshPhones(); };
        FormClosing += async (_, e) =>
        {
            if (canClose) return;
            e.Cancel = true;
            if (shuttingDown) return;
            shuttingDown = true;
            refresh.Dispose();
            render.Dispose();
            lifetime.Cancel();
            var previews = phones.Select(p => p.Preview).OfType<Preview>().ToArray();
            foreach (var phone in phones) StopMirror(phone);
            foreach (var preview in previews) preview.Dispose();
            try { await Task.WhenAll(previews.Select(p => p.Completion)).WaitAsync(TimeSpan.FromSeconds(2)); }
            catch (Exception error) when (error is TimeoutException or OperationCanceledException or IOException) { }
            canClose = true;
            BeginInvoke(Close);
        };
    }

    Control BuildPhoneWindowContent(Phone phone, Phone other)
    {
        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, Padding = new(18, 13, 18, 10), RowCount = 3,
            ColumnCount = 1, Margin = Padding.Empty
        };
        root.RowStyles.Add(new(SizeType.AutoSize));
        root.RowStyles.Add(new(SizeType.Percent, 100));
        root.RowStyles.Add(new(SizeType.AutoSize));

        var header = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 2, RowCount = 2,
            Margin = Padding.Empty
        };
        header.ColumnStyles.Add(new(SizeType.Percent, 100));
        header.ColumnStyles.Add(new(SizeType.AutoSize));
        var title = Theme.Label("Elleson Wireless", 22);
        title.Font = Theme.Font(22, FontStyle.Bold);
        header.Controls.Add(title, 0, 0);
        var actions = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill, AutoSize = true, WrapContents = false,
            FlowDirection = FlowDirection.RightToLeft, Margin = Padding.Empty
        };
        actions.Controls.Add(Theme.Button("Show " + other.Name, () => ShowPhoneWindow(other)));
        actions.Controls.Add(Theme.Button("Refresh", () => _ = RefreshPhones()));
        header.Controls.Add(actions, 1, 0);
        var status = Theme.Label(discoveryMessage, 10, Theme.Muted);
        status.Margin = new(0, 0, 0, 9);
        discoveryLabels.Add(status);
        header.Controls.Add(status, 0, 1);
        header.SetColumnSpan(status, 2);
        root.Controls.Add(header, 0, 0);
                var tabs = new TabControl { Dock = DockStyle.Fill };
        var screen = new TabPage("Screen");
        var files = new TabPage("Files");
        var settingsPage = new TabPage("Settings");
        var browser = new PhoneFiles(tools, () => phone.Active?.TransportId, lifetime.Token, phone.Model);
        screen.Controls.Add(phone.Card);
        files.Controls.Add(browser);
        var options = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown };
        var receiving = new Label { AutoSize = true, Text = "Receive in " + browser.Receiving };
        options.Controls.Add(receiving);
        var save = Theme.Button("Use this folder for incoming files", browser.SaveReceiving);
        save.Dock = DockStyle.Bottom;
        save.Visible = false;
        files.Controls.Add(save);
        save.BringToFront();
        browser.FolderChanged += () => { receiving.Text = "Receive in " + browser.Receiving; save.Visible = false; tabs.SelectedTab = settingsPage; };
        options.Controls.Add(Theme.Button("Choose receiving folder", () => { save.Visible = true; tabs.SelectedTab = files; }));
        settingsPage.Controls.Add(options);
        tabs.TabPages.AddRange([screen, files, settingsPage]);
        tabs.SelectedIndexChanged += async (_, _) => { if (tabs.SelectedTab == files) await browser.Reload(); };
        var body = new Panel { Dock = DockStyle.Fill };
        var drop = new Label { Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleCenter, Visible = false, BackColor = Theme.Field };
        body.Controls.Add(tabs);
        body.Controls.Add(drop);
        browser.EnableDrop(drop, () => {});
        void Highlight(PhoneFiles? source) {
            drop.Visible = source != null && source != browser && phone.Active != null;
            if (drop.Visible) { drop.Text = "Drop to " + phone.Name + Environment.NewLine + browser.Receiving; drop.BringToFront(); }
        }
        PhoneFiles.Dragging += Highlight;
        body.Disposed += (_, _) => PhoneFiles.Dragging -= Highlight;
        var bar = new Label { Text = "Drop files here: " + browser.Receiving, Dock = DockStyle.Bottom, Height = 32, TextAlign = ContentAlignment.MiddleCenter, BackColor = Theme.Field };
        browser.FolderChanged += () => bar.Text = "Drop files here: " + browser.Receiving;
        browser.EnableDrop(bar, () => tabs.SelectedTab = files);
        browser.EnableDrop(tabs, () => tabs.SelectedTab = files);
        body.Controls.Add(bar);
        bar.BringToFront();
        root.Controls.Add(body, 0, 1);

        var footer = Theme.Label(tools.Decoder == null
            ? "FFmpeg is missing. Still previews are available; add FFmpeg for live video."
            : "Click to tap, hold to press, drag to swipe. Keyboard input follows the focused phone.", 9, Theme.Muted);
        footer.Margin = new(0, 9, 0, 0);
        root.Controls.Add(footer, 0, 2);
        return root;
    }

    void SetDiscovery(string message)
    {
        discoveryMessage = message;
        foreach (var label in discoveryLabels)
            if (!label.IsDisposed) label.Text = message;
    }

    void ShowPhoneWindow(Phone phone)
    {
        var window = phone.Window;
        if (window is null || window.IsDisposed) return;
        if (phone == phones[0])
        {
            if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
            Activate();
            return;
        }
        if (window.WindowState == FormWindowState.Minimized) window.WindowState = FormWindowState.Normal;
        if (!window.Visible) { window.Show(); StartPreview(phone); }
        window.Activate();
    }

    Dictionary<string, SavedPhone> LoadSettings()
    {
        try
        {
            if (File.Exists(settings)) return JsonSerializer.Deserialize<Dictionary<string, SavedPhone>>(File.ReadAllText(settings)) ?? [];
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            SetDiscovery("Saved phone details could not be loaded.");
        }
        return [];
    }

    void SaveSettings()
    {
        if (verifyUsb) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(settings)!);
            var values = phones.ToDictionary(p => p.Model, p => new SavedPhone(p.Serial, p.Paired));
            File.WriteAllText(settings + ".tmp", JsonSerializer.Serialize(values));
            File.Move(settings + ".tmp", settings, overwrite: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            SetDiscovery("Phone identity could not be saved. Check local application data permissions.");
        }
    }

    static bool Belongs(MdnsService service, Phone phone) => phone.Serial.Length != 0 &&
        (service.Name.Equals("adb-" + phone.Serial, StringComparison.OrdinalIgnoreCase)
            || service.Name.StartsWith("adb-" + phone.Serial + "-", StringComparison.OrdinalIgnoreCase));

    async Task RefreshPhones()
    {
        if (refreshing || lifetime.IsCancellationRequested) return;
        refreshing = true;
        try
        {
            var deviceTask = tools.Devices(lifetime.Token);
            var discoveryTask = tools.Discover(lifetime.Token);
            await Task.WhenAll(deviceTask, discoveryTask);
            var devices = await deviceTask;
            services = await discoveryTask;
            var available = devices.Where(d => d.State == "device" && d.TransportId.Length > 0 &&
                phones.Any(p => p.Model == d.Model || p.Serial.Length > 0 && d.Address.Equals(p.Serial, StringComparison.OrdinalIgnoreCase))).ToArray();

            var identified = await Task.WhenAll(available.Select(async device =>
                (Device: device, Identity: await tools.Identify(device, lifetime.Token))));
            var changed = false;
            foreach (var phone in phones)
            {
                var matches = identified.Where(entry => entry.Device.Model == phone.Model ||
                    phone.Serial.Length > 0 && entry.Identity.Serial == phone.Serial);
                if (phone.Serial.Length == 0)
                {
                    var first = matches.FirstOrDefault(entry => entry.Device.Usb && entry.Identity.Serial.Length > 0);
                    if (first.Device == null) first = matches.FirstOrDefault(entry => entry.Identity.Serial.Length > 0);
                    if (first.Device != null)
                    {
                        phone.Serial = first.Identity.Serial;
                        changed = true;
                    }
                }
                var confirmed = matches.Where(entry => phone.Serial.Length > 0 && entry.Identity.Serial == phone.Serial &&
                    entry.Identity.Display != null);
                var usb = confirmed.FirstOrDefault(entry => entry.Device.Usb);
                var wireless = confirmed.Where(entry => !entry.Device.Usb)
                    .OrderByDescending(entry => entry.Device.TransportId == phone.Active?.TransportId)
                    .ThenByDescending(entry => entry.Device.Address.Contains("_adb-tls-connect._tcp", StringComparison.OrdinalIgnoreCase))
                    .FirstOrDefault();
                phone.UsbAvailable = usb.Device != null;
                if (wireless.Device != null)
                {
                    changed |= !phone.Paired;
                    phone.Paired = true;
                    phone.PairingRequired = false;
                    phone.LinkPending = false;
                }
                var selected = phone.UsbMode ? usb : wireless;
                SetActive(phone, selected.Device == null ? null : new ActivePhone(selected.Device.Address,
                    selected.Device.TransportId, selected.Identity.Display!, selected.Device.Usb));

                var advertised = services.Where(s => s.Kind == "_adb-tls-connect._tcp" && Belongs(s, phone)).ToArray();
                phone.PairWindow?.SetServices(services.Where(s => s.Kind == "_adb-tls-pairing._tcp").ToArray(), phone.Serial);
                if (wireless.Device == null)
                {
                    var unauthorised = devices.Any(d => d.State == "unauthorized" && !d.Usb &&
                        (d.Address.StartsWith("adb-" + phone.Serial + "-", StringComparison.OrdinalIgnoreCase)
                            || advertised.Any(s => s.Endpoint == d.Address)));
                    if (unauthorised) phone.PairingRequired = true;
                    phone.LinkPending = !phone.PairingRequired && advertised.Length > 0;
                }
            }
            if (changed) SaveSettings();
            fatalPoll = false;
            SetDiscovery($"{phones.Count(p => p.Active is { Usb: false })} wireless online  |  Automatic discovery active");
            var retry = phones.Where(p => !p.PairingRequired && p.Active is not { Usb: false }).SelectMany(p => services
                .Where(s => s.Kind == "_adb-tls-connect._tcp" && Belongs(s, p)).Select(s => (Phone: p, Service: s)))
                .Where(x => !attempted.TryGetValue(x.Service.Endpoint, out var previous) || DateTime.UtcNow - previous > TimeSpan.FromSeconds(12))
                .ToArray();
            foreach (var entry in retry) attempted[entry.Service.Endpoint] = DateTime.UtcNow;
            await Task.WhenAll(retry.Select(entry => Connect(entry.Phone, entry.Service.Endpoint, manual: false)));
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception error) when (error is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            fatalPoll = true;
            SetDiscovery("ADB unavailable · " + error.Message);
            foreach (var phone in phones) SetActive(phone, null);
        }
        finally { refreshing = false; }
    }

    void SetActive(Phone phone, ActivePhone? next)
    {
        if (next == phone.Active) return;
        if (next?.TransportId != phone.Active?.TransportId) phone.Input.Clear();
        StopMirror(phone);
        phone.Preview?.Dispose();
        phone.Preview = null;
        phone.Card.ShowFrame(null);
        phone.Active = next;
        StartPreview(phone);
    }

    void StartPreview(Phone phone)
    {
        if (phone.Window?.Visible != true || phone.Paused || phone.Active is not { } next) return;
        var exe = Path.Combine(AppContext.BaseDirectory, "tools", "scrcpy", "scrcpy.exe");
        if (!phone.UseFallback && File.Exists(exe))
        {
            var start = new System.Diagnostics.ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Path.GetDirectoryName(exe)! };
            start.Environment["ADB"] = tools.Adb;
            foreach (var arg in new[] { "-s", next.Address, "--window-title", phone.Name + " · Elleson Wireless", "--window-x=-16000", "--window-y=-16000", "--window-borderless", "--no-audio", "--max-size=1024", "--max-fps=60", "--video-bit-rate=3M" })
                start.ArgumentList.Add(arg);
            try { phone.Mirror = System.Diagnostics.Process.Start(start); }
            catch (System.ComponentModel.Win32Exception) { phone.UseFallback = true; }
            if (phone.Mirror != null) { phone.MirrorStarted = Environment.TickCount64; return; }
        }
        phone.Preview = new Preview(tools, next);
    }

    static void StopMirror(Phone phone)
    {
        if (phone.Mirror is not { } mirror) return;
        phone.Card.ClearMirror();
        phone.Mirror = null;
        AndroidTools.Stop(mirror);
        mirror.Dispose();
    }

    void PaintLatest()
    {
        foreach (var phone in phones)
        {
            if (phone.Mirror is { HasExited: true } ended)
            {
                bool failed = ended.ExitCode != 0;
                StopMirror(phone);
                phone.Paused = !failed;
                phone.UseFallback = failed;
                if (failed) StartPreview(phone);
            }
            if (phone.Mirror is { } running && !phone.Card.AttachMirror(running) && Environment.TickCount64 - phone.MirrorStarted > 12000)
            {
                StopMirror(phone);
                phone.UseFallback = true;
                StartPreview(phone);
            }
            phone.Preview?.RenderLatest(phone.Card);
            var active = phone.Active;
            var status = active?.Usb == true ? "USB setup" : active != null ? "Wireless online"
                : fatalPoll ? "ADB unavailable" : phone.UsbMode ? "USB unavailable"
                : phone.PairingRequired ? "Needs pairing" : phone.LinkPending ? "Connecting over Wi-Fi…"
                : phone.Paired ? "Wireless offline" : "Needs pairing";
            var description = active != null
                ? (phone.Paused ? "View paused" : phone.Mirror != null ? "Live phone control" : phone.Preview?.Status ?? "Starting preview…")
                : phone.UsbAvailable ? "USB cable detected · setup available" : "Android Wireless debugging";
            var placeholder = active != null ? phone.Paused ? "View paused" : phone.Mirror != null ? "Connecting video…" : "Waiting for the screen"
                : phone.UsbMode ? "Reconnect USB and approve USB debugging" : "Waiting for a wireless connection";
            phone.Card.UpdateState(status, description, active != null, phone.UsbAvailable, phone.UsbMode, phone.Paused,
                phone.Paused ? null : active?.Display, placeholder);
            phone.Card.SetFeedback(phone.Feedback ?? "");
        }

        if (!string.IsNullOrWhiteSpace(verification) && DateTime.UtcNow > verifiedAt)
        {
            verifiedAt = DateTime.UtcNow.AddSeconds(1);
            File.WriteAllLines(verification, phones.Select(p =>
                $"{p.Name}\t{p.Active?.Address}\t{p.Active?.TransportId}\t{p.Preview?.Status}\t{p.Preview?.Frames}\t{p.Card.HasFrame}"));
        }
    }

    void ToggleUsb(Phone phone)
    {
        phone.UsbMode = !phone.UsbMode;
        phone.Paused = false;
        phone.Feedback = null;
        SetActive(phone, null);
        _ = RefreshPhones();
    }

    void ToggleVideo(Phone phone)
    {
        phone.Paused = !phone.Paused;
        StopMirror(phone);
        phone.Preview?.Dispose();
        phone.Preview = null;
        phone.Card.ShowFrame(null);
        StartPreview(phone);
    }

    async Task OpenDeveloperOptions(Phone phone)
    {
        if (phone.Active is not { Usb: true } connection) return;
        try
        {
            var result = await tools.Run(lifetime.Token, "-t", connection.TransportId, "shell", "am", "start", "-a",
                "android.settings.APPLICATION_DEVELOPMENT_SETTINGS");
            phone.Feedback = result.Code == 0 ? "Select Wireless debugging on the phone preview." : result.Detail;
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
    }

    async void EnqueueInput(Phone phone, string[] args)
    {
        if (phone.Active is not { } target || phone.Input.Count >= 24) return;
        phone.Input.Enqueue((target, args));
        if (phone.Sending) return;
        phone.Sending = true;
        try
        {
            while (phone.Input.TryDequeue(out var item) && !lifetime.IsCancellationRequested)
            {
                if (item.Phone.TransportId != phone.Active?.TransportId) continue;
                var result = await tools.Run(lifetime.Token, ["-t", item.Phone.TransportId, "shell", "input", "-d", "0", .. item.Args]);
                phone.Feedback = result.Code == 0 ? null : "Input failed · " + result.Detail.Split('\n')[0];
            }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception error) when (error is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            phone.Feedback = "Input failed · " + error.Message;
        }
        finally { phone.Sending = false; }
    }

    void ShowPairing(Phone phone)
    {
        if (phone.PairWindow is { IsDisposed: false } open) { open.Activate(); return; }
        var dialog = new PairWindow(phone.Name, async (endpoint, code) =>
        {
            if (services.Any(s => s.Endpoint == endpoint && s.Kind == "_adb-tls-connect._tcp"))
                return "That is the connection port. Use Connect below, or take a fresh code and port from Android’s pairing dialog.";
            if (phones.Any(other => other != phone && services.Any(s => s.Endpoint == endpoint && Belongs(s, other))))
                return "That address is advertised by the other phone. Use the address shown on " + phone.Name + ".";
            if (!await tools.Pair(endpoint, code, lifetime.Token))
                return "Pairing failed. Request a fresh code and use the port from the pairing dialog.";
            phone.Paired = true;
            phone.PairingRequired = false;
            phone.Feedback = "Pairing accepted. Waiting for the wireless connection.";
            SaveSettings();
            _ = RefreshPhones();
            return "Pairing accepted. Wait for Wireless online, or use the main screen's connection address below.";
        }, async endpoint =>
        {
            if (services.Any(s => s.Endpoint == endpoint && s.Kind == "_adb-tls-pairing._tcp"))
                return "That is the pairing port. Use the address on Android’s main Wireless debugging screen.";
            if (phones.Any(other => other != phone && services.Any(s => s.Endpoint == endpoint && Belongs(s, other))))
                return "That address is advertised by the other phone. Use the address shown on " + phone.Name + ".";
            var status = await Connect(phone, endpoint, manual: true);
            _ = RefreshPhones();
            return status;
        });
        phone.PairWindow = dialog;
        dialog.FormClosed += (_, _) => phone.PairWindow = null;
        dialog.SetServices(services.Where(s => s.Kind == "_adb-tls-pairing._tcp").ToArray(), phone.Serial);
        dialog.StartPosition = FormStartPosition.Manual;
        var area = Screen.FromControl(this).WorkingArea;
        var left = phone == phones[0] ? Right - dialog.Width - 18 : Left + 18;
        dialog.Location = new(Math.Clamp(left, area.Left, Math.Max(area.Left, area.Right - dialog.Width)),
            Math.Clamp(Top + 45, area.Top, Math.Max(area.Top, area.Bottom - dialog.Height)));
        dialog.Show(this);
    }

    async Task<string> Connect(Phone phone, string endpoint, bool manual)
    {
        var result = await tools.Run(lifetime.Token, "connect", endpoint);
        var detail = result.Detail;
        bool connected = result.Output.Contains("connected to", StringComparison.OrdinalIgnoreCase)
            && !result.Output.Contains("failed", StringComparison.OrdinalIgnoreCase);
        if (connected)
        {
            phone.PairingRequired = false;
            if (manual) phone.Feedback = "ADB connected. Checking phone identity…";
            return "ADB connected. Checking the phone identity.";
        }
        if (detail.Contains("authenticate", StringComparison.OrdinalIgnoreCase) ||
            detail.Contains("unauthorized", StringComparison.OrdinalIgnoreCase))
            phone.PairingRequired = true;
        if (manual) phone.Feedback = "Connection failed. Check the current Wi-Fi address and port.";
        return phone.PairingRequired ? "Android has not authorized this connection. Pair this phone again."
            : "Could not connect. Check the address, current port and Wireless debugging on the phone.";
    }
}
