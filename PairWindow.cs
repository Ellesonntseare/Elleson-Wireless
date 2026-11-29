namespace EllesonWireless;

sealed class PairWindow : Form
{
    readonly ComboBox address = new() { Dock = DockStyle.Fill, DropDownStyle = ComboBoxStyle.DropDown };
    readonly TextBox code = new() { Dock = DockStyle.Fill, MaxLength = 6, UseSystemPasswordChar = true };
    readonly TextBox connect = new() { Dock = DockStyle.Fill, PlaceholderText = "192.168.1.20:40123" };
    readonly Label result = Theme.Label("", 10, Theme.Online);
    readonly Button pairButton, connectButton;
    readonly Func<string, string, Task<string>> pair;
    readonly Func<string, Task<string>> link;

    public PairWindow(string phone, Func<string, string, Task<string>> pair, Func<string, Task<string>> link)
    {
        this.pair = pair;
        this.link = link;
        Text = $"Pair or connect · {phone}";
        ClientSize = new(470, 520);
        MinimumSize = new(450, 550);
        AutoScaleMode = AutoScaleMode.Dpi;
        StartPosition = FormStartPosition.CenterParent;
        BackColor = Theme.Background;
        ForeColor = Theme.Text;
        Font = Theme.Font(10);
        MaximizeBox = false;
        MinimizeBox = false;

        var layout = new TableLayoutPanel { AutoScroll = true, Dock = DockStyle.Fill, ColumnCount = 1, Padding = new(18) };
        layout.ColumnStyles.Add(new(SizeType.Percent, 100));
        var heading = Theme.Label("Pair " + phone, 18);
        heading.Font = Theme.Font(18, FontStyle.Bold);
        Add(heading);
        Add(Instructions("On the phone, open Developer options → Wireless debugging. Approve the network if Android prompts, then choose Pair device with pairing code."));
        Add(Theme.Label("Pairing IP address and port", 10));
        address.Margin = new(0, 0, 0, 9);
        Add(address);
        Add(Theme.Label("Six-digit pairing code", 10));
        code.Margin = new(0, 0, 0, 9);
        Add(code);
        pairButton = Theme.Button("Pair phone", () => _ = PairNow(), primary: true);
        Add(pairButton);
        var manual = Theme.Label("Connect an already paired phone", 13);
        manual.Margin = new(0, 18, 0, 6);
        Add(manual);
        Add(Instructions("Use IP address & port from the main Wireless debugging screen. This port can change."));
        connect.Margin = new(0, 0, 0, 9);
        Add(connect);
        connectButton = Theme.Button("Connect", () => _ = ConnectNow());
        Add(connectButton);
        result.MaximumSize = new(415, 0);
        result.Margin = new(0, 10, 0, 0);
        Add(result);
        Controls.Add(layout);
        AcceptButton = pairButton;

        void Add(Control control)
        {
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.Controls.Add(control, 0, layout.RowCount++);
        }

        static Label Instructions(string text)
        {
            var label = Theme.Label(text, 10, Theme.Muted);
            label.MaximumSize = new(405, 0);
            label.Margin = new(0, 0, 0, 12);
            return label;
        }
    }

    public void SetServices(MdnsService[] services, string serial)
    {
        var endpoints = services.Select(s => s.Endpoint).Distinct().Order().ToArray();
        if (address.DroppedDown || address.Items.Cast<string>().SequenceEqual(endpoints)) return;
        var typed = address.Text;
        address.Items.Clear();
        address.Items.AddRange(endpoints);
        var matches = services.Where(s => serial.Length > 0 &&
            (s.Name.Equals("adb-" + serial, StringComparison.OrdinalIgnoreCase) ||
             s.Name.StartsWith("adb-" + serial + "-", StringComparison.OrdinalIgnoreCase)))
            .Select(s => s.Endpoint).Distinct().ToArray();
        address.Text = typed.Length > 0 ? typed : matches.Length == 1 ? matches[0] : "";
    }

    async Task PairNow()
    {
        if (!AndroidTools.TryEndpoint(address.Text, out var endpoint))
        {
            result.Text = "Enter the IP address and port shown in the pairing dialog.";
            return;
        }
        var value = code.Text;
        if (value.Length != 6 || value.Any(ch => !char.IsAsciiDigit(ch)))
        {
            result.Text = "Enter the six-digit code shown by Android.";
            return;
        }
        code.Clear();
        await Execute("Waiting for Android pairing…", () => pair(endpoint, value));
    }

    async Task ConnectNow()
    {
        if (!AndroidTools.TryEndpoint(connect.Text, out var endpoint))
        {
            result.Text = "Enter the IP address and port from the main Wireless debugging screen.";
            return;
        }
        await Execute("Connecting to the phone…", () => link(endpoint));
    }

    async Task Execute(string message, Func<Task<string>> action)
    {
        if (!pairButton.Enabled) return;
        pairButton.Enabled = connectButton.Enabled = false;
        result.Text = message;
        try
        {
            var response = await action();
            if (!IsDisposed) result.Text = response;
        }
        catch (OperationCanceledException) { }
        catch (Exception error) when (error is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            if (!IsDisposed) result.Text = "ADB could not complete this request.";
        }
        finally
        {
            if (!IsDisposed) pairButton.Enabled = connectButton.Enabled = true;
        }
    }
}
