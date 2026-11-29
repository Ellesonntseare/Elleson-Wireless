namespace EllesonWireless;

sealed class PhoneFiles : UserControl
{
    sealed record Entry(string Name, bool Folder);
    sealed record Transfer(string Transport, string Path, string Name);
    static Transfer? currentDrag;
    public static event Action<PhoneFiles?>? Dragging;
    readonly string settingsPath;
    public string Receiving { get; private set; } = Root + "/Download";
    public event Action? FolderChanged;
    public void SaveReceiving() {
        if (listedTransport == null || listedTransport != transport()) { status.Text = "Open a folder on the connected phone first."; return; }
        try {
            Directory.CreateDirectory(Path.GetDirectoryName(settingsPath)!);
            File.WriteAllText(settingsPath + ".tmp", folder);
            File.Move(settingsPath + ".tmp", settingsPath, true);
            Receiving = folder;
            FolderChanged?.Invoke();
        } catch (Exception ex) { status.Text = ex.Message; }
    }
    readonly AndroidTools tools;
    readonly Func<string?> transport;
    readonly CancellationToken lifetime;
    readonly ListView list = new() { Dock = DockStyle.Fill, View = View.List, MultiSelect = false };
    readonly Label location = new() { AutoSize = true };
    readonly Label status = new() { Dock = DockStyle.Bottom, AutoSize = true };
    const string Root = "/sdcard";
    string folder = Root + "/Download";
    string? listedTransport;
    int generation;
    bool copying;
    static string Quote(string s) => "'" + s.Replace("'", "'\\''") + "'";

    public PhoneFiles(AndroidTools tools, Func<string?> transport, CancellationToken lifetime, string model)
    {
        settingsPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Elleson Wireless", model + "-receive.txt");
        try {
            if (File.Exists(settingsPath)) {
                var saved = File.ReadAllText(settingsPath);
                if ((saved == Root || saved.StartsWith(Root + "/")) && !saved.Split('/').Contains("..")) Receiving = saved;
            }
        } catch (IOException) { } catch (UnauthorizedAccessException) { }
        this.tools = tools;
        this.transport = transport;
        this.lifetime = lifetime;
        Dock = DockStyle.Fill;
        var bar = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true };
        var up = new Button { Text = "Up" };
        var reload = new Button { Text = "Refresh" };
        up.Click += async (_, _) => { if (folder != Root) folder = folder[..folder.LastIndexOf('/')]; await Reload(); };
        reload.Click += async (_, _) => await Reload();
        bar.Controls.AddRange([up, reload, location]);
        Controls.Add(list);
        Controls.Add(bar);
        Controls.Add(status);
        list.DoubleClick += async (_, _) => {
            if (list.SelectedItems.Count == 1 && list.SelectedItems[0].Tag is Entry { Folder: true } e)
            { folder += "/" + e.Name; await Reload(); }
        };
        list.ItemDrag += (_, args) => {
            if (listedTransport == null || listedTransport != transport() || args.Item is not ListViewItem { Tag: Entry { Folder: false } e }) return;
            var id = listedTransport;
            var remote = folder + "/" + e.Name;
            // Explorer requests FileDrop data only when it needs the actual local path.
            var data = new ExportData(() => Stage(id, remote, e.Name));
            currentDrag = new Transfer(id, remote, e.Name);
            try { Dragging?.Invoke(this); list.DoDragDrop(data, DragDropEffects.Copy); }
            catch (Exception ex) { status.Text = ex.Message; }
            finally { currentDrag = null; Dragging?.Invoke(null); }
        };
        EnableDrop(list, () => {});
    }

    sealed class ExportData(Func<string> stage) : DataObject
    {
        string[]? paths;
        public override string[] GetFormats(bool autoConvert) => [..base.GetFormats(autoConvert), DataFormats.FileDrop];
        public override bool GetDataPresent(string format, bool autoConvert) => format == DataFormats.FileDrop || base.GetDataPresent(format, autoConvert);
        public override object? GetData(string format, bool autoConvert) => format == DataFormats.FileDrop ? paths ??= [stage()] : base.GetData(format, autoConvert);
    }

    string Stage(string id, string remote, string name)
    {
        if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) throw new IOException("Rename this file before copying it to Windows.");
        var cache = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "EllesonWirelessExports"));
        foreach (var previous in cache.EnumerateDirectories()) {
            if (Guid.TryParseExact(previous.Name, "N", out _) && previous.LastWriteTimeUtc < DateTime.UtcNow.AddDays(-1) && !previous.Attributes.HasFlag(FileAttributes.ReparsePoint)) {
                try { foreach (var old in previous.GetFiles()) old.Delete(); previous.Delete(); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
        }
        var dir = cache.CreateSubdirectory(Guid.NewGuid().ToString("N"));
        var path = Path.Combine(dir.FullName, name);
        try {
            Run(id, "pull", remote, path).GetAwaiter().GetResult();
            return path;
        } catch { if (File.Exists(path)) File.Delete(path); dir.Delete(); throw; }
    }

    public async Task Reload()
    {
        int ticket = ++generation;
        list.Items.Clear();
        listedTransport = null;
        location.Text = folder;
        var id = transport();
        if (id == null) { status.Text = "Connect this phone to browse files."; return; }
        try {
            string script = "cd " + Quote(folder) + " || exit 1; for f in *; do if [ -d \"$f\" ]; then printf 'D%s\\0' \"$f\"; elif [ -f \"$f\" ]; then printf 'F%s\\0' \"$f\"; fi; done";
            string result = await Run(id, "shell", "-T", script);
            if (ticket != generation || transport() != id || IsDisposed) return;
            foreach (var row in result.Split('\0', StringSplitOptions.RemoveEmptyEntries)) {
                var e = new Entry(row[1..], row[0] == 'D');
                list.Items.Add(new ListViewItem(e.Name + (e.Folder ? "/" : "")) { Tag = e });
            }
            listedTransport = id;
            if (!copying) status.Text = "Drag a file to the other phone’s Files tab.";
        } catch (Exception ex) { if (!IsDisposed && ticket == generation) status.Text = ex.Message; }
    }

    public void EnableDrop(Control control, Action show)
    {
        control.AllowDrop = true;
        Transfer? Get(DragEventArgs e) => currentDrag;
        control.DragEnter += (_, e) => {
            if (!copying && transport() is string id && (Get(e) is Transfer file ? file.Transport != id : e.Data?.GetDataPresent(DataFormats.FileDrop) == true))
            { e.Effect = DragDropEffects.Copy; show(); }
        };
        control.DragDrop += async (_, e) => {
            if (copying || transport() is not string dest) return;
            var file = Get(e);
            if (file?.Transport == dest) return;
            string[] paths = file == null ? e.Data?.GetData(DataFormats.FileDrop) as string[] ?? [] : [Path.GetTempFileName()];
            if (paths.Length == 0) return;
            var destination = Receiving;
            copying = true;
            try {
              foreach (var local in paths) {
                var name = file?.Name ?? Path.GetFileName(local);
                var target = destination + "/" + name;
                var temp = destination + "/.elleson-" + Guid.NewGuid().ToString("N");
                try {
                status.Text = "Copying " + name + "…";
                if (file != null) await Run(file.Transport, "pull", file.Path, local);
                if (!File.Exists(local)) throw new IOException("Select files to copy.");
                await Run(dest, "push", local, temp);
                await Run(dest, "shell", "-T", "if [ -e " + Quote(target) + " ] || [ -L " + Quote(target) + " ]; then echo 'Name already exists' >&2; exit 1; fi; mv -nT " + Quote(temp) + " " + Quote(target) + " && [ ! -e " + Quote(temp) + " ]");
                } finally {
                    try { await Run(dest, "shell", "-T", "rm -f " + Quote(temp)); } catch { }
                    if (file != null) File.Delete(local);
                }
              }
              await Reload();
              status.Text = "Copied to " + destination;
            } catch (Exception ex) { if (!IsDisposed) status.Text = "Copy failed: " + ex.Message; }
            finally { copying = false; }
        };
    }

    async Task<string> Run(string id, params string[] args)
    {
        using var process = AndroidTools.Start(tools.Adb, ["-t", id, ..args]);
        using var cancel = lifetime.Register(() => AndroidTools.Stop(process));
        var errors = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEndAsync();
        await process.WaitForExitAsync(lifetime).ConfigureAwait(false);
        var detail = (await errors.ConfigureAwait(false)).Trim();
        var result = await output.ConfigureAwait(false);
        if (process.ExitCode != 0) throw new IOException(detail.Length > 0 ? detail : result.Trim());
        return result;
    }
}
