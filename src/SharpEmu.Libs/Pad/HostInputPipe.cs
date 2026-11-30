// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.IO.Pipes;

namespace SharpEmu.Libs.Pad;

// With SHARPEMU_INPUT_PIPE set, a named pipe (that name, or "sharpemu-input" for "1") takes key commands from a test
// script and holds them on the pad whatever window has focus: "down <vk>", "up <vk>", or "tap <vk> [ms]", with the
// Windows virtual-key code in decimal or 0x hex. The user's own keyboard is unaffected.
internal static class HostInputPipe
{
    private static int _started;

    public static void StartIfRequested()
    {
        var setting = Environment.GetEnvironmentVariable("SHARPEMU_INPUT_PIPE");
        if (string.IsNullOrWhiteSpace(setting) || setting == "0" || Interlocked.Exchange(ref _started, 1) != 0)
        {
            return;
        }

        var name = setting == "1" ? "sharpemu-input" : setting;
        var thread = new Thread(() => Serve(name)) { IsBackground = true, Name = "SharpEmu input pipe" };
        thread.Start();
        Console.Error.WriteLine($@"[LOADER][INFO] Input pipe listening: \.\pipe\{name}");
    }

    private static void Serve(string name)
    {
        while (true)
        {
            try
            {
                using var pipe = new NamedPipeServerStream(name, PipeDirection.In, 1, PipeTransmissionMode.Byte);
                pipe.WaitForConnection();
                using var reader = new StreamReader(pipe);
                while (reader.ReadLine() is { } line)
                {
                    Apply(line);
                }
            }
            catch (Exception exception) when (exception is IOException or InvalidOperationException)
            {
                Thread.Sleep(200);
            }
        }
    }

    private static void Apply(string line)
    {
        var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts is ["checkpoints"])
        {
            // LOCAL DIAGNOSTIC: the GPU checkpoints each queue last reached, for a stall that never loses the device.
            SharpEmu.Libs.Gpu.Vulkan.DeviceFaultReport.WriteCheckpointsNow();
            return;
        }

        if (parts is ["renderdoc"])
        {
            // LOCAL DIAGNOSTIC: the next complete guest frame goes to RenderDoc (SHARPEMU_RENDERDOC=1), as F12 does.
            SharpEmu.Libs.VideoOut.RenderDocCapture.RequestCapture();
            return;
        }

        if (parts.Length < 2 || !TryParseKey(parts[1], out var key))
        {
            return;
        }

        switch (parts[0])
        {
            case "down":
                HostWindowInput.SetScriptedKey(key, true);
                break;
            case "up":
                HostWindowInput.SetScriptedKey(key, false);
                break;
            case "tap":
                HostWindowInput.SetScriptedKey(key, true);
                Thread.Sleep(parts.Length > 2 && int.TryParse(parts[2], out var hold) ? Math.Clamp(hold, 16, 10000) : 120);
                HostWindowInput.SetScriptedKey(key, false);
                break;
        }
    }

    private static bool TryParseKey(string text, out int key) =>
        text.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            ? int.TryParse(text[2..], System.Globalization.NumberStyles.HexNumber, null, out key)
            : int.TryParse(text, out key);
}
