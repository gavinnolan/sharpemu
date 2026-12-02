// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Text;

namespace SharpEmu.CLI;

// The emulator's redirected stderr: lines are appended to a buffer and written by a background thread every 50 ms, so a
// thread that logs (the render thread's profile reports) does not wait for each line's pipe write. GTA VI's render thread
// spent 7.7% of its time in those flushes. Lines that report a failure are written at once, since the process may end
// right after them; process exit drains the rest. SHARPEMU_STDERR_SYNC=1 keeps the default per-line flush.
internal sealed class BackgroundFlushWriter : TextWriter
{
    private const int MaxPendingChars = 8 << 20;
    private readonly Stream _stream;
    private readonly object _gate = new();
    private readonly object _writeGate = new();
    private StringBuilder _pending = new(64 * 1024);
    private StringBuilder _spare = new(64 * 1024);

    public BackgroundFlushWriter(Stream stream)
    {
        _stream = stream;
        var thread = new Thread(Run) { IsBackground = true, Name = "SharpEmu-StderrWriter" };
        thread.Start();
        AppDomain.CurrentDomain.ProcessExit += (_, _) => Drain();
        AppDomain.CurrentDomain.UnhandledException += (_, _) => Drain();
    }

    public override Encoding Encoding { get; } = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    public override void Write(char value)
    {
        lock (_gate) _pending.Append(value);
    }

    public override void Write(string? value)
    {
        if (value is null) return;
        Append(value, newLine: false);
    }

    public override void Write(char[] buffer, int index, int count)
    {
        lock (_gate) _pending.Append(buffer, index, count);
    }

    public override void WriteLine(string? value) => Append(value ?? "", newLine: true);

    public override void WriteLine() => Append("", newLine: true);

    public override void Flush() => Drain();

    private void Append(string value, bool newLine)
    {
        bool large;
        lock (_gate)
        {
            _pending.Append(value);
            if (newLine) _pending.Append(CoreNewLine);
            large = _pending.Length >= MaxPendingChars;
        }

        if (large || IsFailure(value)) Drain();
    }

    private static bool IsFailure(string value) =>
        value.Contains("[FATAL]", StringComparison.Ordinal) || value.Contains("EXCEPTION", StringComparison.Ordinal) ||
        value.Contains("DeviceLost", StringComparison.Ordinal) || value.Contains("Device lost", StringComparison.Ordinal);

    private void Run()
    {
        while (true)
        {
            Thread.Sleep(50);
            try
            {
                Drain();
            }
            catch (IOException)
            {
                return;
            }
            catch (ObjectDisposedException)
            {
                return;
            }
        }
    }

    // Swaps the buffers under the append lock and writes outside it, one writer at a time, in order.
    private void Drain()
    {
        lock (_writeGate)
        {
            StringBuilder text;
            lock (_gate)
            {
                if (_pending.Length == 0) return;
                text = _pending;
                _pending = _spare;
                _spare = text;
            }

            foreach (var chunk in text.GetChunks())
            {
                var bytes = Encoding.GetBytes(chunk.Span.ToArray());
                _stream.Write(bytes, 0, bytes.Length);
            }

            _stream.Flush();
            text.Clear();
        }
    }
}
