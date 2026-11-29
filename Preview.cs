using System.Buffers;
using System.Diagnostics;

namespace EllesonWireless;

sealed class Preview : IDisposable
{
    readonly CancellationTokenSource stop = new();
    readonly object gate = new();
    Bitmap? pending;
    (byte[] Bytes, int Width, int Height)? decoded;
    bool disposed;
    volatile bool live;
    volatile bool firstVideoFrame;
    volatile string status = "Starting video…";
    public string Status => status;
    public ActivePhone Phone { get; }
    public long Frames => Interlocked.Read(ref frameCount);
    long frameCount;
    readonly Task worker;
    public Task Completion => worker;

    public Preview(AndroidTools tools, ActivePhone phone)
    {
        Phone = phone;
        worker = Task.Run(() => Run(tools, stop.Token));
    }

    public void RenderLatest(PhoneCard card)
    {
        Bitmap? still;
        (byte[] Bytes, int Width, int Height)? video;
        lock (gate)
        {
            still = pending;
            video = decoded;
            pending = null;
            decoded = null;
        }
        if (video is not { } frame)
        {
            if (still != null) card.ShowFrame(still);
            return;
        }
        still?.Dispose();
        try { card.ShowVideo(frame.Bytes, frame.Width, frame.Height); }
        finally { ArrayPool<byte>.Shared.Return(frame.Bytes); }
    }

    void PublishStill(Bitmap frame)
    {
        lock (gate)
        {
            if (disposed || live) { frame.Dispose(); return; }
            pending?.Dispose();
            pending = frame;
            Interlocked.Increment(ref frameCount);
        }
    }

    byte[] PublishVideo(byte[] pixels, int width, int height, int frameBytes)
    {
        lock (gate)
        {
            if (disposed) return pixels;
            var recycled = decoded?.Bytes;
            decoded = (pixels, width, height);
            pending?.Dispose();
            pending = null;
            firstVideoFrame = true;
            live = true;
            Interlocked.Increment(ref frameCount);
            // If the UI is busy, replace its pending frame. Never queue older video.
            return recycled ?? ArrayPool<byte>.Shared.Rent(frameBytes);
        }
    }

    async Task Run(AndroidTools tools, CancellationToken cancellation)
    {
        var screenshots = Screenshots(tools, cancellation);
        try
        {
            if (tools.Decoder == null) return;
            while (!cancellation.IsCancellationRequested)
            {
                try
                {
                    await StreamVideo(tools, cancellation).ConfigureAwait(false);
                }
                catch (Exception error) when (error is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                    status = "Video interrupted · retrying";
                }
                live = false;
                await Task.Delay(firstVideoFrame ? 500 : 1200, cancellation).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            try { await screenshots.ConfigureAwait(false); }
            catch (OperationCanceledException) { }
        }
    }

    async Task Screenshots(AndroidTools tools, CancellationToken cancellation)
    {
        try
        {
            // Cover encoder startup, sleep, and decoder failures with still images.
            while (!cancellation.IsCancellationRequested)
            {
                if (!live)
                {
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
                    deadline.CancelAfter(2500);
                    using var adb = AndroidTools.Start(tools.Adb, ["-t", Phone.TransportId, "exec-out", "screencap", "-p"]);
                    using var stopCapture = deadline.Token.Register(() => AndroidTools.Stop(adb));
                    using var png = new MemoryStream();
                    var errors = adb.StandardError.ReadToEndAsync(deadline.Token);
                    try
                    {
                        await adb.StandardOutput.BaseStream.CopyToAsync(png, deadline.Token).ConfigureAwait(false);
                        await adb.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
                        await errors.ConfigureAwait(false);
                        if (adb.ExitCode == 0 && png.Length > 8)
                        {
                            png.Position = 0;
                            using var image = Image.FromStream(png);
                            PublishStill(new Bitmap(image));
                            if (!live) status = tools.Decoder == null ? "Still preview · FFmpeg required for live video"
                                : firstVideoFrame ? "Still preview · restarting live video" : "Still preview · waiting for live video";
                        }
                    }
                    catch (Exception error) when (error is IOException or ArgumentException ||
                        error is OperationCanceledException && !cancellation.IsCancellationRequested) { }
                    finally { AndroidTools.Stop(adb); }
                }
                await Task.Delay(live ? 700 : 350, cancellation).ConfigureAwait(false);
            }
        }
        catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            if (!live) status = "Preview unavailable";
        }
    }

    async Task StreamVideo(AndroidTools tools, CancellationToken cancellation)
    {
        var display = Phone.Display;
        var scale = Math.Min(1.0, 960.0 / Math.Max(display.Width, display.Height));
        var width = Math.Max(16, (int)Math.Round(display.Width * scale / 16) * 16);
        var height = Math.Max(16, (int)Math.Round(display.Height * scale / 16) * 16);
        using var attempts = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        attempts.CancelAfter(TimeSpan.FromSeconds(14));
        using var decoder = AndroidTools.Start(tools.Decoder!, [
            "-hide_banner", "-loglevel", "error", "-nostats", "-probesize", "32", "-analyzeduration", "0",
            "-fpsprobesize", "0", "-threads", "1", "-flags", "low_delay", "-blocksize", "4096",
            "-f", "h264", "-i", "pipe:0", "-an", "-vf", $"scale={width}:{height}:flags=fast_bilinear",
            "-pix_fmt", "bgr24", "-threads", "1", "-vsync", "0", "-flush_packets", "1",
            "-f", "rawvideo", "pipe:1"
        ], input: true);
        // Keep stdin open while streaming. The phone stops its own encoder when the host closes the pipe.
        var capture = $"exec 3<&0; screenrecord --output-format=h264 --time-limit=0 --bit-rate=2500000 --size={width}x{height} - & " +
            "video=$!; (cat <&3; kill -HUP \"$video\") >/dev/null 2>&1 & guard=$!; " +
            "wait \"$video\"; result=$?; kill \"$guard\" 2>/dev/null; exit \"$result\"";
        using var adb = AndroidTools.Start(tools.Adb, ["-t", Phone.TransportId, "shell", "-T", capture], input: true);
        using var stopVideo = attempts.Token.Register(() =>
        {
            try { adb.StandardInput.Close(); }
            catch (Exception error) when (error is IOException or InvalidOperationException) { }
            AndroidTools.Stop(decoder);
        });
        var decoderErrors = decoder.StandardError.ReadToEndAsync(attempts.Token);
        var adbErrors = adb.StandardError.ReadToEndAsync(attempts.Token);
        var pump = Pump(adb, decoder, attempts.Token);
        var frameBytes = width * height * 3;
        var bytes = ArrayPool<byte>.Shared.Rent(frameBytes);
        try
        {
            var output = decoder.StandardOutput.BaseStream;
            while (true)
            {
                await output.ReadExactlyAsync(bytes.AsMemory(0, frameBytes), attempts.Token).ConfigureAwait(false);
                // Keep a live-stream watchdog active. ADB can stay connected while Wi-Fi
                // stops delivering frames; without this timeout the preview hangs forever.
                attempts.CancelAfter(TimeSpan.FromSeconds(2.5));
                bytes = PublishVideo(bytes, width, height, frameBytes);
                status = "Live video";
            }
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            status = firstVideoFrame ? "Video stalled · reconnecting" : "Waiting for the screen · try Wake";
        }
        catch (EndOfStreamException)
        {
            status = "Video interrupted · retrying";
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(bytes);
            attempts.Cancel();
            try { await adb.WaitForExitAsync().WaitAsync(TimeSpan.FromMilliseconds(750)).ConfigureAwait(false); }
            catch (TimeoutException) { }
            AndroidTools.Stop(adb);
            AndroidTools.Stop(decoder);
            try { await Task.WhenAll(pump, decoderErrors, adbErrors).ConfigureAwait(false); }
            catch (Exception error) when (error is IOException or OperationCanceledException) { }
        }
    }

    static async Task Pump(Process adb, Process decoder, CancellationToken cancellation)
    {
        var source = adb.StandardOutput.BaseStream;
        var destination = decoder.StandardInput.BaseStream;
        try
        {
            var bytes = new byte[16 * 1024];
            int count;
            while ((count = await source.ReadAsync(bytes, cancellation).ConfigureAwait(false)) > 0)
            {
                await destination.WriteAsync(bytes.AsMemory(0, count), cancellation).ConfigureAwait(false);
                await destination.FlushAsync(cancellation).ConfigureAwait(false);
            }
        }
        finally
        {
            await destination.DisposeAsync().ConfigureAwait(false);
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            pending?.Dispose();
            pending = null;
            if (decoded is { } frame) ArrayPool<byte>.Shared.Return(frame.Bytes);
            decoded = null;
            stop.Cancel();
        }
        _ = worker.ContinueWith(task =>
        {
            _ = task.Exception;
            stop.Dispose();
        }, TaskScheduler.Default);
    }
}
