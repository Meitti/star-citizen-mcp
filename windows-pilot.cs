public static partial class StarCitizenWindow
{
    private static readonly Mutex InputOwner = new Mutex(false, @"Local\StarCitizenMcpInput");
    private static PilotReference lastPilotFrame;
    private static PilotSession pilot;
    private static readonly int[] TakeoverKeys = {
        0x01, 0x02, 0x04, 0x1B, 0x70, 0x71, 0x73, 0x7A, 0x09, 0x12, 0x10, 0x11, 0x20,
        'W', 'A', 'S', 'D', 'Q', 'E', 'X', 'F', 'Z', 'B', 'N', 'Y',
        0x25, 0x26, 0x27, 0x28
    };

    private sealed class PilotReference
    {
        public string Id;
        public IntPtr Window;
        public Rectangle Bounds;
        public int DisplayWidth, DisplayHeight;
        public PilotFrame Frame;
    }

    private sealed class PilotSession : IDisposable
    {
        public IntPtr Window;
        public Rectangle Bounds;
        public PilotFrame Frame;
        public Bitmap Screen;
        public Graphics Capture;
        public PilotPatch Target, FirstAnchor, SecondAnchor;
        public Point Aim, LastTarget;
        public int PreviousError, MotionFailures;
        public bool PreviousHorizontal, SentPulse;

        public void Dispose()
        {
            if (Capture != null) Capture.Dispose();
            if (Screen != null) Screen.Dispose();
            if (Frame != null) Frame.Dispose();
        }
    }

    public static void BeginManualInput()
    {
        if (pilot != null)
            throw new InvalidOperationException("Stop the autopilot before sending other game input.");
        EnterInput();
    }

    public static void EndManualInput() { InputOwner.ReleaseMutex(); }

    private static void EnterInput()
    {
        try
        {
            if (!InputOwner.WaitOne(0))
                throw new InvalidOperationException("Another Star Citizen MCP session is controlling the game.");
        }
        catch (AbandonedMutexException)
        {
            // Windows transferred ownership after the other process exited.
        }
    }

    private static string RememberPilotFrame(IntPtr window, Rectangle bounds, Bitmap original, int width, int height)
    {
        if (lastPilotFrame != null)
            lastPilotFrame.Frame.Dispose();
        lastPilotFrame = null;
        var frame = new PilotFrame(bounds.Width, bounds.Height);
        try { frame.Update(original); }
        catch { frame.Dispose(); throw; }
        lastPilotFrame = new PilotReference {
            Id = Guid.NewGuid().ToString(), Window = window, Bounds = bounds,
            DisplayWidth = width, DisplayHeight = height, Frame = frame
        };
        return lastPilotFrame.Id;
    }

    public static object PreparePilot(string frameId, int aimX, int aimY, int targetX, int targetY,
                                      int firstX, int firstY, int secondX, int secondY)
    {
        PilotReference reference = lastPilotFrame;
        if (reference == null || reference.Id != frameId)
            throw new InvalidOperationException("Capture a fresh cockpit image before starting the autopilot.");
        BeginManualInput();
        var session = new PilotSession { Window = reference.Window, Bounds = reference.Bounds };
        try
        {
            CheckPilotInput(0, false);
            CheckPilotWindow(session);
            Point aim = ScalePilotPoint(reference, aimX, aimY);
            Point target = ScalePilotPoint(reference, targetX, targetY);
            Point first = ScalePilotPoint(reference, firstX, firstY);
            Point second = ScalePilotPoint(reference, secondX, secondY);
            if (Math.Abs(aim.X - reference.Frame.Width / 2) > reference.Frame.Width / 10 ||
                Math.Abs(aim.Y - reference.Frame.Height / 2) > reference.Frame.Height / 6)
                throw new ArgumentException("Choose the flight reticle near the center of the cockpit.");
            if (PilotDistance(first, second) < 48 || PilotDistance(first, target) < 26 ||
                PilotDistance(second, target) < 26 || PilotDistance(first, aim) < 26 || PilotDistance(second, aim) < 26)
                throw new ArgumentException("Choose two distinct fixed HUD features away from the reticle and target.");

            session.Aim = aim;
            session.Target = new PilotPatch(reference.Frame, target.X, target.Y);
            session.FirstAnchor = new PilotPatch(reference.Frame, first.X, first.Y);
            session.SecondAnchor = new PilotPatch(reference.Frame, second.X, second.Y);
            session.Frame = new PilotFrame(session.Bounds.Width, session.Bounds.Height);
            session.Screen = new Bitmap(session.Bounds.Width, session.Bounds.Height, PixelFormat.Format24bppRgb);
            session.Capture = Graphics.FromImage(session.Screen);
            session.LastTarget = target;
            CapturePilot(session);
            ReadPilotTarget(session, 18);
            pilot = session;
            return PilotReading(session, false);
        }
        catch
        {
            session.Dispose();
            EndManualInput();
            throw;
        }
    }

    public static object PilotStep()
    {
        PilotSession session = pilot;
        if (session == null)
            throw new InvalidOperationException("There is no active autopilot.");
        CheckPilotInput(0);
        CapturePilot(session);
        ReadPilotTarget(session, 30);
        int x = session.LastTarget.X - session.Aim.X;
        int y = session.LastTarget.Y - session.Aim.Y;
        bool horizontal = Math.Abs(x) >= Math.Abs(y);
        int error = horizontal ? x : y;
        if (Math.Abs(error) <= 4)
        {
            session.SentPulse = false;
            session.MotionFailures = 0;
            return PilotReading(session, false);
        }

        if (session.SentPulse)
        {
            int current = session.PreviousHorizontal ? x : y;
            bool movedTowardAim = (session.PreviousError - current) * Math.Sign(session.PreviousError) >= 1;
            session.MotionFailures = movedTowardAim ? 0 : session.MotionFailures + 1;
            if (session.MotionFailures >= 3)
                throw new InvalidOperationException("The ship did not steer toward the marker. Check the cockpit view and arrow-key flight bindings.");
        }

        uint key = horizontal ? (error > 0 ? 0x27u : 0x25u) : (error > 0 ? 0x26u : 0x28u);
        int duration = Math.Min(110, 38 + Math.Abs(error) / 2);
        CheckPilotInput(0);
        CheckPilotWindow(session);
        Input release = PhysicalKey(key, true);
        SendOne(PhysicalKey(key, false));
        try
        {
            var timer = Stopwatch.StartNew();
            while (timer.ElapsedMilliseconds < duration)
            {
                Thread.Sleep(12);
                CheckPilotWindow(session);
                CheckPilotInput((int)key);
            }
        }
        finally { SendOne(release); }
        session.SentPulse = true;
        session.PreviousHorizontal = horizontal;
        session.PreviousError = error;
        return PilotReading(session, true);
    }

    public static object ReleasePilot()
    {
        PilotSession session = pilot;
        pilot = null;
        if (session != null)
        {
            try { session.Dispose(); }
            finally { EndManualInput(); }
        }
        return new { released = session != null };
    }

    private static object PilotReading(PilotSession session, bool correction)
    {
        int x = session.LastTarget.X - session.Aim.X;
        int y = session.LastTarget.Y - session.Aim.Y;
        return new {
            aligned = Math.Abs(x) <= 4 && Math.Abs(y) <= 4,
            offsetX = Math.Round((double)x / session.Frame.Width, 4),
            offsetY = Math.Round((double)y / session.Frame.Height, 4),
            correction
        };
    }

    private static int PilotDistance(Point a, Point b)
    {
        return Math.Max(Math.Abs(a.X - b.X), Math.Abs(a.Y - b.Y));
    }

    private static Point ScalePilotPoint(PilotReference reference, int x, int y)
    {
        if (x < 0 || x >= reference.DisplayWidth || y < 0 || y >= reference.DisplayHeight)
            throw new ArgumentException("The autopilot point is outside the cockpit capture.");
        return new Point {
            X = (int)((x + 0.5) * reference.Frame.Width / reference.DisplayWidth),
            Y = (int)((y + 0.5) * reference.Frame.Height / reference.DisplayHeight)
        };
    }

    private static void CheckPilotWindow(PilotSession session)
    {
        RequireForeground(session.Window);
        if (ClientBounds(session.Window) != session.Bounds)
            throw new InvalidOperationException("The game window moved or resized.");
    }

    private static void CheckPilotInput(int ownKey, bool detectEscapeTap = true)
    {
        foreach (int key in TakeoverKeys)
            if (key != ownKey && (GetAsyncKeyState(key) & (key == 0x1B && detectEscapeTap ? 0x8001 : 0x8000)) != 0)
                throw new InvalidOperationException("The player took over the controls.");
    }

    private static void CapturePilot(PilotSession session)
    {
        CheckPilotWindow(session);
        session.Capture.CopyFromScreen(session.Bounds.Location, System.Drawing.Point.Empty, session.Bounds.Size);
        CheckPilotWindow(session);
        session.Frame.Update(session.Screen);
    }

    private static void ReadPilotTarget(PilotSession session, int radius)
    {
        if (!session.FirstAnchor.StillAtReference(session.Frame) || !session.SecondAnchor.StillAtReference(session.Frame))
            throw new InvalidOperationException("The fixed cockpit HUD features changed or are obscured.");
        int x = session.LastTarget.X, y = session.LastTarget.Y;
        if (!session.Target.Find(session.Frame, ref x, ref y, radius))
            throw new InvalidOperationException("The selected marker was lost or could not be distinguished from another marker.");
        session.LastTarget = new Point { X = x, Y = y };
    }
}

// The pilot analyzes a small grayscale frame in the Windows helper. It only sends offsets to Node.
internal sealed class PilotFrame : IDisposable
{
    public readonly int Width, Height;
    private readonly Bitmap scaled;
    private readonly Graphics graphics;
    private readonly byte[] row;
    private readonly byte[] luma;

    public PilotFrame(int sourceWidth, int sourceHeight)
    {
        Width = Math.Min(sourceWidth, 1024);
        Height = Math.Max(1, (int)Math.Round((double)sourceHeight * Width / sourceWidth));
        scaled = new Bitmap(Width, Height, PixelFormat.Format24bppRgb);
        graphics = Graphics.FromImage(scaled);
        graphics.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.Bilinear;
        graphics.CompositingMode = System.Drawing.Drawing2D.CompositingMode.SourceCopy;
        row = new byte[Width * 3];
        luma = new byte[Width * Height];
    }

    public byte At(int x, int y) { return luma[y * Width + x]; }

    public void Update(Bitmap source)
    {
        graphics.DrawImage(source, new Rectangle(0, 0, Width, Height));
        BitmapData data = scaled.LockBits(new Rectangle(0, 0, Width, Height), ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
        try
        {
            for (int y = 0; y < Height; y++)
            {
                Marshal.Copy(IntPtr.Add(data.Scan0, y * data.Stride), row, 0, row.Length);
                for (int x = 0; x < Width; x++)
                {
                    int offset = x * 3;
                    luma[y * Width + x] = (byte)((29 * row[offset] + 150 * row[offset + 1] + 77 * row[offset + 2]) >> 8);
                }
            }
        }
        finally { scaled.UnlockBits(data); }
    }

    public void Dispose()
    {
        graphics.Dispose();
        scaled.Dispose();
    }
}

internal sealed class PilotPatch
{
    private const int Half = 9;
    private const int Side = 2 * Half + 1;
    private const int Count = Side * Side;
    private readonly byte[] pixels = new byte[Count];
    private readonly double[] scores = new double[61 * 61];
    private readonly int originX, originY, referenceSum;
    private readonly double referenceVariance;

    public PilotPatch(PilotFrame frame, int x, int y)
    {
        if (!Fits(frame, x, y))
            throw new ArgumentException("Choose HUD features and a marker away from the screen edges.");
        originX = x;
        originY = y;
        int sum = 0, squares = 0, index = 0;
        for (int row = y - Half; row <= y + Half; row++)
            for (int col = x - Half; col <= x + Half; col++)
            {
                int pixel = frame.At(col, row);
                pixels[index++] = (byte)pixel;
                sum += pixel;
                squares += pixel * pixel;
            }
        referenceSum = sum;
        referenceVariance = squares - (double)sum * sum / Count;
        if (referenceVariance < Count * 100)
            throw new ArgumentException("Choose a HUD feature with more contrast.");
    }

    private static bool Fits(PilotFrame frame, int x, int y)
    {
        return x >= Half && y >= Half && x + Half < frame.Width && y + Half < frame.Height;
    }

    private double Compare(PilotFrame frame, int x, int y)
    {
        if (!Fits(frame, x, y)) return -1;
        int sum = 0, squares = 0, product = 0, index = 0;
        for (int row = y - Half; row <= y + Half; row++)
            for (int col = x - Half; col <= x + Half; col++)
            {
                int pixel = frame.At(col, row);
                sum += pixel;
                squares += pixel * pixel;
                product += pixel * pixels[index++];
            }
        double variance = squares - (double)sum * sum / Count;
        if (variance < Count * 40) return -1;
        return (product - (double)referenceSum * sum / Count) / Math.Sqrt(referenceVariance * variance);
    }

    public bool StillAtReference(PilotFrame frame)
    {
        for (int dy = -1; dy <= 1; dy++)
            for (int dx = -1; dx <= 1; dx++)
                if (Compare(frame, originX + dx, originY + dy) >= 0.79) return true;
        return false;
    }

    public bool Find(PilotFrame frame, ref int x, ref int y, int radius)
    {
        int startX = x - radius, startY = y - radius;
        int bestX = x, bestY = y, index = 0;
        double best = -1;
        for (int dy = 0; dy <= 2 * radius; dy++)
            for (int dx = 0; dx <= 2 * radius; dx++)
            {
                double score = Compare(frame, startX + dx, startY + dy);
                scores[index++] = score;
                if (score <= best) continue;
                best = score;
                bestX = startX + dx;
                bestY = startY + dy;
            }
        if (best < 0.77) return false;
        index = 0;
        for (int dy = 0; dy <= 2 * radius; dy++)
            for (int dx = 0; dx <= 2 * radius; dx++)
                if (scores[index++] >= best - 0.045 &&
                    Math.Max(Math.Abs(startX + dx - bestX), Math.Abs(startY + dy - bestY)) >= Half)
                    return false;
        x = bestX;
        y = bestY;
        return true;
    }
}
