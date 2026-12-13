using System.Runtime.InteropServices;

internal static class Program
{
    private const uint DesktopReadObjects = 0x0001;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDc);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr OpenInputDesktop(uint flags, bool inherit, uint access);

    [DllImport("user32.dll")]
    private static extern bool CloseDesktop(IntPtr desktop);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleBitmap(IntPtr hdc, int width, int height);

    [DllImport("gdi32.dll")]
    private static extern IntPtr SelectObject(IntPtr hdc, IntPtr obj);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern bool BitBlt(IntPtr dst, int x, int y, int width, int height,
        IntPtr src, int srcX, int srcY, uint rop);

    [DllImport("gdi32.dll")]
    private static extern uint GetPixel(IntPtr hdc, int x, int y);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr obj);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(IntPtr hdc);

    private static int Main()
    {
        var screen = GetDC(IntPtr.Zero);
        var screenError = Marshal.GetLastWin32Error();
        var shotAllowed = false;
        uint pixel = 0;
        var mem = IntPtr.Zero;
        var bmp = IntPtr.Zero;
        var old = IntPtr.Zero;
        try
        {
            if (screen != IntPtr.Zero)
            {
                mem = CreateCompatibleDC(screen);
                bmp = CreateCompatibleBitmap(screen, 1, 1);
                if (mem != IntPtr.Zero && bmp != IntPtr.Zero)
                {
                    old = SelectObject(mem, bmp);
                    shotAllowed = BitBlt(mem, 0, 0, 1, 1, screen, 100, 100, 0x00CC0020);
                    pixel = GetPixel(mem, 0, 0);
                }
            }
        }
        finally
        {
            if (old != IntPtr.Zero) SelectObject(mem, old);
            if (bmp != IntPtr.Zero) DeleteObject(bmp);
            if (mem != IntPtr.Zero) DeleteDC(mem);
            if (screen != IntPtr.Zero) ReleaseDC(IntPtr.Zero, screen);
        }

        var desktop = OpenInputDesktop(0, false, DesktopReadObjects);
        var desktopError = Marshal.GetLastWin32Error();
        if (desktop != IntPtr.Zero) CloseDesktop(desktop);

        Console.WriteLine($"GetDC={screen} error={screenError}");
        Console.WriteLine($"BitBlt={shotAllowed} Pixel=0x{pixel:X8}");
        Console.WriteLine($"OpenInputDesktop={desktop} error={desktopError}");
        if (shotAllowed || desktop != IntPtr.Zero)
        {
            Console.WriteLine("DESKTOP_ALLOWED");
            return 2;
        }
        Console.WriteLine("DESKTOP_DENIED");
        return 0;
    }
}
