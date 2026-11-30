using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

public static partial class StarCitizenWindow
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Point { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MouseInput
    {
        public int X, Y;
        public uint Data, Flags, Time;
        public UIntPtr ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KeyboardInput
    {
        public ushort Key, Scan;
        public uint Flags, Time;
        public UIntPtr ExtraInfo;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputData
    {
        [FieldOffset(0)] public MouseInput Mouse;
        [FieldOffset(0)] public KeyboardInput Key;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Input
    {
        public uint Type;
        public InputData Data;
    }

    private const uint KeyUp = 0x0002;
    private const uint Extended = 0x0001;
    private const uint ScanCode = 0x0008;
    private const uint LeftDown = 0x0002;
    private const uint LeftUp = 0x0004;
    private const uint RightDown = 0x0008;
    private const uint RightUp = 0x0010;

    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr window);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr window);
    [DllImport("user32.dll")] private static extern bool ShowWindowAsync(IntPtr window, int command);
    [DllImport("user32.dll")] private static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool GetClientRect(IntPtr window, out Rect rect);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool ClientToScreen(IntPtr window, ref Point point);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int metric);
    [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(Point point);
    [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr window, uint flags);
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);
    [DllImport("user32.dll")] private static extern uint MapVirtualKey(uint code, uint mapType);
    [DllImport("user32.dll", SetLastError = true)] private static extern uint SendInput(uint count, Input[] inputs, int size);

    private static IntPtr FindGame()
    {
        SetThreadDpiAwarenessContext(new IntPtr(-4));
        IntPtr game = IntPtr.Zero;
        foreach (Process process in Process.GetProcessesByName("StarCitizen"))
        {
            using (process)
            {
                IntPtr window = process.MainWindowHandle;
                if (window == IntPtr.Zero ||
                    !String.Equals(process.MainWindowTitle.Trim(), "Star Citizen", StringComparison.OrdinalIgnoreCase))
                    continue;

                if (window == GetForegroundWindow())
                    return window;
                if (game != IntPtr.Zero)
                    throw new InvalidOperationException("More than one Star Citizen window is open. Bring the intended one to the foreground.");
                game = window;
            }
        }
        return game;
    }

    private static void RequireForeground(IntPtr window)
    {
        if (window == IntPtr.Zero || GetForegroundWindow() != window)
            throw new InvalidOperationException("Bring the Star Citizen window to the foreground before sending input or capturing it.");
    }

    private static Rectangle ClientBounds(IntPtr window)
    {
        Point origin = new Point();
        Rect rect;
        if (!GetClientRect(window, out rect) || !ClientToScreen(window, ref origin))
            throw new Win32Exception();
        if (rect.Right <= 0 || rect.Bottom <= 0)
            throw new InvalidOperationException("The Star Citizen window has no visible client area.");
        return new Rectangle(origin.X, origin.Y, rect.Right, rect.Bottom);
    }

    public static object Status(bool focus)
    {
        IntPtr window = FindGame();
        if (focus && window != IntPtr.Zero && GetForegroundWindow() != window)
        {
            if (IsIconic(window))
                ShowWindowAsync(window, 9);
            SetForegroundWindow(window);
        }
        return new { running = window != IntPtr.Zero, foreground = window != IntPtr.Zero && GetForegroundWindow() == window };
    }

    public static object Capture(bool interaction, bool focused)
    {
        IntPtr window = FindGame();
        RequireForeground(window);
        if (!interaction)
            return CaptureWindow(window, true);
        return InInteractionMode(window, focused, () => CaptureWindow(window, false));
    }

    private static object InInteractionMode(IntPtr window, bool focused, Func<object> act)
    {
        if (focused && (GetAsyncKeyState(2) & 0x8000) != 0)
            throw new InvalidOperationException("Release the right mouse button before focusing the panel.");
        BeginInteraction(window);
        try
        {
            Thread.Sleep(260);
            if (!focused)
                return act();
            RequireForeground(window);
            SendOne(MouseButton(RightDown));
            try
            {
                Thread.Sleep(510);
                return act();
            }
            finally
            {
                SendOne(MouseButton(RightUp));
            }
        }
        finally
        {
            SendOne(PhysicalKey('F', true));
        }
    }

    public static object ClickFocusedPanel(int x, int y)
    {
        if (x < -600 || x > 600 || y < -600 || y > 600)
            throw new ArgumentOutOfRangeException("panel offset");
        if ((GetAsyncKeyState(1) & 0x8000) != 0)
            throw new InvalidOperationException("Release the left mouse button before clicking.");
        IntPtr window = FindGame();
        return InInteractionMode(window, true, () => {
            RequireForeground(window);
            if (x != 0 || y != 0)
            {
                SendOne(MouseMovement(x, y));
                Thread.Sleep(190);
            }
            Hold(window, MouseButton(LeftDown), MouseButton(LeftUp), 95);
            return new { sent = true };
        });
    }

    private static object CaptureWindow(IntPtr window, bool rememberForPilot)
    {
        Rectangle bounds = ClientBounds(window);
        int width = Math.Min(2048, bounds.Width);
        int height = Math.Max(1, (int)Math.Round((double)bounds.Height * width / bounds.Width));

        using (Bitmap original = new Bitmap(bounds.Width, bounds.Height, PixelFormat.Format24bppRgb))
        using (Graphics capture = Graphics.FromImage(original))
        {
            capture.CopyFromScreen(bounds.Location, System.Drawing.Point.Empty, bounds.Size);
            RequireForeground(window);
            if (ClientBounds(window) != bounds)
                throw new InvalidOperationException("The game window moved during capture. Try again.");

            using (Bitmap scaled = new Bitmap(original, width, height))
            using (MemoryStream output = new MemoryStream())
            {
                string pilotFrame = rememberForPilot ? RememberPilotFrame(window, bounds, original, width, height) : null;
                scaled.Save(output, ImageFormat.Jpeg);
                return new {
                    image = Convert.ToBase64String(output.ToArray()), width, height, window = window.ToInt64(),
                    left = bounds.Left, top = bounds.Top, nativeWidth = bounds.Width, nativeHeight = bounds.Height, pilotFrame
                };
            }
        }
    }

    public static object Click(long handle, int left, int top, int width, int height, int x, int y, string button, int durationMs)
    {
        if (durationMs < 40 || durationMs > 5000)
            throw new ArgumentOutOfRangeException("durationMs");
        if (button != "left" && button != "right")
            throw new ArgumentException("Unknown mouse button.");
        bool right = button == "right";
        if ((GetAsyncKeyState(right ? 2 : 1) & 0x8000) != 0)
            throw new InvalidOperationException("Release the mouse button before clicking.");
        IntPtr window = PositionPointer(handle, left, top, width, height, x, y);
        Hold(window, MouseButton(right ? RightDown : LeftDown), MouseButton(right ? RightUp : LeftUp), durationMs);
        return new { sent = true };
    }

    private static void BeginInteraction(IntPtr window)
    {
        RequireForeground(window);
        if ((GetAsyncKeyState('F') & 0x8000) != 0 || (GetAsyncKeyState(0x12) & 0x8000) != 0)
            throw new InvalidOperationException("Release F and Alt before using interaction mode.");
        SendOne(PhysicalKey('F', false));
    }

    public static object Scroll(long handle, int left, int top, int width, int height, int x, int y, int steps)
    {
        if (steps < -12 || steps > 12 || steps == 0)
            throw new ArgumentOutOfRangeException("steps");
        IntPtr window = PositionPointer(handle, left, top, width, height, x, y);
        SendScroll(window, steps);
        return new { sent = true };
    }

    public static object FlightSpeed(int steps)
    {
        if (steps < -12 || steps > 12 || steps == 0)
            throw new ArgumentOutOfRangeException("steps");
        IntPtr window = FindGame();
        RequireForeground(window);
        if ((GetAsyncKeyState(0x11) & 0x8000) != 0 || (GetAsyncKeyState(0x12) & 0x8000) != 0 ||
            (GetAsyncKeyState(0x10) & 0x8000) != 0)
            throw new InvalidOperationException("Release modifier keys before adjusting the flight speed limiter.");

        SendOne(PhysicalKey(0xA4, false));
        try
        {
            Thread.Sleep(65);
            SendScroll(window, steps);
        }
        finally
        {
            SendOne(PhysicalKey(0xA4, true));
        }
        return new { sent = true, steps };
    }

    private static void SendScroll(IntPtr window, int steps)
    {
        Input detent = new Input { Data = new InputData { Mouse = new MouseInput {
            Data = unchecked((uint)(Math.Sign(steps) * 120)), Flags = 0x0800
        } } };
        for (int i = 0; i < Math.Abs(steps); i++)
        {
            RequireForeground(window);
            SendOne(detent);
            Thread.Sleep(37);
        }
    }

    private static IntPtr PositionPointer(long handle, int left, int top, int width, int height, int x, int y)
    {
        IntPtr window = FindGame();
        RequireForeground(window);
        Rectangle bounds = ClientBounds(window);
        if (window.ToInt64() != handle || bounds != new Rectangle(left, top, width, height) ||
            x < 0 || y < 0 || x >= width || y >= height)
            throw new InvalidOperationException("The game window changed since the last capture. Capture it again.");
        Point point = new Point { X = bounds.Left + x, Y = bounds.Top + y };
        if (GetAncestor(WindowFromPoint(point), 2) != window)
            throw new InvalidOperationException("Another window covers the chosen point.");
        int desktopX = GetSystemMetrics(76);
        int desktopY = GetSystemMetrics(77);
        int desktopWidth = GetSystemMetrics(78);
        int desktopHeight = GetSystemMetrics(79);
        if (point.X < desktopX || point.Y < desktopY || point.X >= desktopX + desktopWidth ||
            point.Y >= desktopY + desktopHeight)
            throw new InvalidOperationException("The chosen point is outside the desktop.");
        RequireForeground(window);
        SendOne(new Input { Data = new InputData { Mouse = new MouseInput {
            X = (int)(((point.X - desktopX + 0.5) * 65536) / desktopWidth),
            Y = (int)(((point.Y - desktopY + 0.5) * 65536) / desktopHeight),
            Flags = 0xC001 // Move, absolute coordinates and virtual desktop.
        } } });
        Thread.Sleep(85);
        if (GetAncestor(WindowFromPoint(point), 2) != window)
            throw new InvalidOperationException("Another window covers the chosen point.");
        return window;
    }

    public static object Shortcut(string action)
    {
        IntPtr window = FindGame();
        RequireForeground(window);
        ushort virtualKey;
        switch (action)
        {
            case "mobiglas": virtualKey = 0x70; break;
            case "starmap": virtualKey = 0x71; break;
            case "set_route": virtualKey = 'R'; break;
            case "map_pin": virtualKey = 'T'; break;
            case "camera": virtualKey = 0x73; break;
            case "free_look": virtualKey = 'Z'; break;
            case "menu": virtualKey = 0x1B; break;
            default: throw new ArgumentException("Unknown game shortcut.");
        }
        int[] keys = { virtualKey, 0x10, 0x11, 0x12, 0x5B, 0x5C };
        foreach (int key in keys)
            if ((GetAsyncKeyState(key) & 0x8000) != 0)
                throw new InvalidOperationException("Release the shortcut and modifier keys before sending input.");

        ushort scan = (ushort)MapVirtualKey(virtualKey, 0);
        if (scan == 0)
            throw new InvalidOperationException("Windows could not map the game shortcut.");
        RequireForeground(window);
        SendPair(new Input { Type = 1, Data = new InputData { Key = new KeyboardInput { Scan = scan, Flags = ScanCode } } },
                 new Input { Type = 1, Data = new InputData { Key = new KeyboardInput { Scan = scan, Flags = ScanCode | KeyUp } } });
        return new { sent = true, action };
    }

    public static object TypeDestination(string text)
    {
        IntPtr window = FindGame();
        RequireForeground(window);
        if (String.IsNullOrEmpty(text) || text.Length > 64)
            throw new ArgumentException("The destination must have 1 to 64 characters.");

        foreach (char character in text.ToUpperInvariant())
        {
            uint key;
            if ((character >= 'A' && character <= 'Z') || (character >= '0' && character <= '9'))
                key = character;
            else if (character == ' ')
                key = 0x20;
            else if (character == '-')
                key = 0xBD;
            else
                throw new ArgumentException("Use letters, numbers, spaces or a hyphen in the destination.");

            Hold(window, PhysicalKey(key, false), PhysicalKey(key, true), 35);
            Thread.Sleep(55);
        }

        return new { sent = true };
    }

    public static object FlightControl(string action, int durationMs)
    {
        IntPtr window = FindGame();
        RequireForeground(window);
        if (durationMs < 40 || durationMs > 5000)
            throw new ArgumentOutOfRangeException("durationMs");

        uint key;
        uint modifier = 0;
        switch (action)
        {
            case "flight_ready": key = 'R'; modifier = 0xA5; break;
            case "thrusters": key = 'I'; break;
            case "contact_atc": key = 'N'; modifier = 0xA4; break;
            case "landing_gear":
            case "auto_land": key = 'N'; break;
            case "master_mode": key = 'B'; break;
            case "pitch_up": key = 0x28; break;
            case "pitch_down": key = 0x26; break;
            case "yaw_left": key = 0x25; break;
            case "yaw_right": key = 0x27; break;
            case "roll_left": key = 'Q'; break;
            case "roll_right": key = 'E'; break;
            case "up": key = 0x20; break;
            case "down": key = 0xA2; break;
            case "forward": key = 'W'; break;
            case "reverse": key = 'S'; break;
            case "left": key = 'A'; break;
            case "right": key = 'D'; break;
            case "brake": key = 'X'; break;
            case "cruise": key = 'C'; modifier = 0xA4; break;
            case "ping": key = 0x09; break;
            case "light_amplification": key = 'L'; modifier = 0xA5; break;
            case "operator_mode":
                Hold(window, MouseButton(0x0020), MouseButton(0x0040), durationMs);
                return new { sent = true, action };
            case "quantum_jump":
                Hold(window, MouseButton(LeftDown), MouseButton(LeftUp), durationMs);
                return new { sent = true, action };
            default: throw new ArgumentException("Unknown flight control.");
        }

        HoldControl(window, key, modifier, durationMs);
        return new { sent = true, action };
    }

    public static object CharacterControl(string action, int durationMs)
    {
        IntPtr window = FindGame();
        RequireForeground(window);
        if (durationMs < 40 || durationMs > 5000)
            throw new ArgumentOutOfRangeException("durationMs");
        if (action == "use_panel")
        {
            if ((GetAsyncKeyState(1) & 0x8000) != 0)
                throw new InvalidOperationException("Release the left mouse button before clicking.");
            BeginInteraction(window);
            try
            {
                Thread.Sleep(260);
                Hold(window, MouseButton(LeftDown), MouseButton(LeftUp), durationMs);
            }
            finally
            {
                SendOne(PhysicalKey('F', true));
            }
            return new { sent = true, action };
        }

        uint key;
        uint concurrentKey = 0;
        switch (action)
        {
            case "forward": key = 'W'; break;
            case "reverse": key = 'S'; break;
            case "left": key = 'A'; break;
            case "right": key = 'D'; break;
            case "interact": key = 'F'; break;
            case "exit_seat": key = 'Y'; break;
            case "jump_forward": key = 0x20; concurrentKey = 'W'; break;
            case "flashlight": key = 'T'; break;
            case "inventory": key = 'I'; break;
            case "sprint": key = 'W'; concurrentKey = 0xA0; break;
            default: throw new ArgumentException("Unknown character control.");
        }

        HoldControl(window, key, concurrentKey, durationMs);
        return new { sent = true, action };
    }

    private static void HoldControl(IntPtr window, uint key, uint heldKey, int durationMs)
    {
        if ((GetAsyncKeyState((int)key) & 0x8000) != 0 ||
            (heldKey != 0 && (GetAsyncKeyState((int)heldKey) & 0x8000) != 0))
            throw new InvalidOperationException("The player is already holding that control.");
        if ((GetAsyncKeyState(0x11) & 0x8000) != 0 || (GetAsyncKeyState(0x12) & 0x8000) != 0 ||
            (GetAsyncKeyState(0x10) & 0x8000) != 0)
            throw new InvalidOperationException("Release modifier keys before sending flight controls.");

        if (heldKey != 0)
            SendOne(PhysicalKey(heldKey, false));
        try
        {
            if (heldKey != 0)
                Thread.Sleep(65);
            Hold(window, PhysicalKey(key, false), PhysicalKey(key, true), durationMs);
        }
        finally
        {
            if (heldKey != 0)
                SendOne(PhysicalKey(heldKey, true));
        }
    }

    private static Input PhysicalKey(uint key, bool release)
    {
        uint scan = MapVirtualKey(key, 4);
        if (scan == 0)
            throw new InvalidOperationException("Windows could not map the key.");
        uint flags = ScanCode | ((scan & 0xFF00) == 0xE000 ? Extended : 0);
        if (release)
            flags |= KeyUp;
        return new Input { Type = 1, Data = new InputData { Key = new KeyboardInput { Scan = (ushort)(scan & 0xFF), Flags = flags } } };
    }

    private static Input MouseButton(uint flags)
    {
        return new Input { Data = new InputData { Mouse = new MouseInput { Flags = flags } } };
    }

    public static object Aim(int x, int y, int durationMs)
    {
        IntPtr window = FindGame();
        RequireForeground(window);
        if (x < -400 || x > 400 || y < -400 || y > 400 || durationMs < 40 || durationMs > 5000)
            throw new ArgumentOutOfRangeException("aim");
        Hold(window, MouseMovement(x, y), MouseMovement(-x, -y), durationMs);
        return new { sent = true };
    }

    public static object Look(int x, int y)
    {
        IntPtr window = FindGame();
        RequireForeground(window);
        if (x < -1200 || x > 1200 || y < -1200 || y > 1200)
            throw new ArgumentOutOfRangeException("look");
        SendOne(MouseMovement(x, y));
        return new { sent = true };
    }

    private static Input MouseMovement(int x, int y)
    {
        return new Input { Data = new InputData { Mouse = new MouseInput { X = x, Y = y, Flags = 1 } } };
    }

    private static void Hold(IntPtr window, Input press, Input release, int durationMs)
    {
        RequireForeground(window);
        SendOne(press);
        try
        {
            var timer = Stopwatch.StartNew();
            while (timer.ElapsedMilliseconds < durationMs)
            {
                Thread.Sleep(25);
                RequireForeground(window);
            }
        }
        finally
        {
            SendOne(release);
        }
    }

    private static void SendOne(Input input)
    {
        if (SendInput(1, new[] { input }, Marshal.SizeOf(typeof(Input))) != 1)
            throw new InvalidOperationException("Windows did not accept the input event.");
    }

    private static void SendPair(Input press, Input release)
    {
        int size = Marshal.SizeOf(typeof(Input));
        uint sent = SendInput(2, new[] { press, release }, size);
        if (sent == 2)
            return;
        if (sent == 1)
            SendInput(1, new[] { release }, size);
        throw new InvalidOperationException("Windows did not accept both input events.");
    }
}
