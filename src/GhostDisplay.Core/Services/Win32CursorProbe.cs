using System.Runtime.InteropServices;
using GhostDisplay.Core.Native;

namespace GhostDisplay.Core.Services;

public static class Win32CursorProbe
{
    private const int HTTRANSPARENT = -1;
    private static readonly IntPtr WaitCursor = Win32Native.LoadCursorW(IntPtr.Zero, new IntPtr(Win32Native.IDC_WAIT));
    private static readonly IntPtr AppStartingCursor = Win32Native.LoadCursorW(IntPtr.Zero, new IntPtr(Win32Native.IDC_APPSTARTING));

    public static bool IsDisallowedWaitCursor(IntPtr hCursor) =>
        hCursor != IntPtr.Zero &&
        ((WaitCursor != IntPtr.Zero && hCursor == WaitCursor) ||
         (AppStartingCursor != IntPtr.Zero && hCursor == AppStartingCursor));

    public static bool TryHitTest(IntPtr root, int screenX, int screenY, out int htCode)
    {
        htCode = 0;
        if (root == IntPtr.Zero || !Win32Native.IsWindow(root))
            return false;

        IntPtr hwnd = ResolveDeepestChild(root, screenX, screenY, out _, out _);
        if (hwnd == IntPtr.Zero)
            hwnd = root;

        IntPtr result = Win32Native.SendMessageTimeoutW(
            hwnd,
            Win32Native.WM_NCHITTEST,
            IntPtr.Zero,
            MakeLParam(screenX, screenY),
            Win32Native.SMTO_ABORTIFHUNG,
            15,
            out IntPtr ht);
        if (result == IntPtr.Zero)
            return false;

        long htVal = ht.ToInt64();
        htCode = unchecked((int)htVal);
        return htVal != HTTRANSPARENT;
    }

    public static IntPtr ResolveDeepestChild(IntPtr root, int screenX, int screenY, out int clientX, out int clientY)
    {
        clientX = screenX;
        clientY = screenY;
        IntPtr cur = root;
        const uint flags = Win32Native.CWP_SKIPINVISIBLE | Win32Native.CWP_SKIPDISABLED | Win32Native.CWP_SKIPTRANSPARENT;

        for (int depth = 0; depth < 6; depth++)
        {
            var pt = new Win32Native.POINT { X = screenX, Y = screenY };
            if (!Win32Native.ScreenToClient(cur, ref pt))
                return cur == root ? IntPtr.Zero : cur;

            clientX = pt.X;
            clientY = pt.Y;

            IntPtr child = Win32Native.ChildWindowFromPointEx(cur, pt, flags);
            if (child == IntPtr.Zero || child == cur || !Win32Native.IsWindow(child))
                break;

            cur = child;
        }

        return cur;
    }

    public static bool TryProbeCursor(IntPtr root, int screenX, int screenY, out IntPtr hCursor, out int error) =>
        TryProbeCursor(root, screenX, screenY, out hCursor, out error, out _);

    public static bool TryProbeCursor(
        IntPtr root,
        int screenX,
        int screenY,
        out IntPtr hCursor,
        out int error,
        out bool isHitTransparent)
    {
        hCursor = IntPtr.Zero;
        error = 0;
        isHitTransparent = false;

        if (root == IntPtr.Zero || !Win32Native.IsWindow(root))
            return false;

        IntPtr hwnd = ResolveDeepestChild(root, screenX, screenY, out int clientX, out int clientY);
        if (hwnd == IntPtr.Zero)
            return false;

        uint tid = Win32Native.GetWindowThreadProcessId(hwnd, out _);
        uint myTid = Win32Native.GetCurrentThreadId();
        if (tid == 0 || tid == myTid)
            return false;

        IntPtr clientLp = MakeLParam(clientX, clientY);
        Win32Native.SendMessageTimeoutW(
            hwnd,
            Win32Native.WM_MOUSEMOVE,
            IntPtr.Zero,
            clientLp,
            Win32Native.SMTO_ABORTIFHUNG,
            20,
            out _);

        IntPtr screenLp = MakeLParam(screenX, screenY);
        Win32Native.SendMessageTimeoutW(
            hwnd,
            Win32Native.WM_NCHITTEST,
            IntPtr.Zero,
            screenLp,
            Win32Native.SMTO_ABORTIFHUNG,
            20,
            out IntPtr ht);

        long htVal = ht.ToInt64();
        if (htVal == HTTRANSPARENT)
        {
            isHitTransparent = true;
            return false;
        }

        int htCode = htVal > 0 ? (int)(htVal & 0xFFFF) : 1;
        IntPtr setCursorLp = MakeLParam(htCode, Win32Native.WM_MOUSEMOVE);
        Win32Native.SendMessageTimeoutW(
            hwnd,
            Win32Native.WM_SETCURSOR,
            hwnd,
            setCursorLp,
            Win32Native.SMTO_ABORTIFHUNG,
            20,
            out _);

        if (!Win32Native.AttachThreadInput(myTid, tid, true))
        {
            error = Marshal.GetLastWin32Error();
            return false;
        }

        try
        {
            IntPtr probed = Win32Native.GetCursor();
            if (!IsDisallowedWaitCursor(probed))
                hCursor = probed;
        }
        finally
        {
            Win32Native.AttachThreadInput(myTid, tid, false);
        }

        return hCursor != IntPtr.Zero;
    }

    [ThreadStatic]
    private static bool _threadQueueInitialized;

    [ThreadStatic]
    private static byte[]? _keyStateScratch;

    private static byte[] EnsureThreadQueueAndKeyBuffer()
    {
        if (!_threadQueueInitialized)
        {
            Win32Native.PeekMessageW(out _, IntPtr.Zero, 0, 0, Win32Native.PM_NOREMOVE);
            _threadQueueInitialized = true;
        }
        return _keyStateScratch ??= new byte[256];
    }

    private static void ApplyMkButtonsToKeyState(byte[] ks, int mkMask)
    {
        ks[Win32Native.VK_LBUTTON] = (mkMask & Win32Native.MK_LBUTTON) != 0 ? (byte)0x80 : (byte)0x00;
        ks[Win32Native.VK_RBUTTON] = (mkMask & Win32Native.MK_RBUTTON) != 0 ? (byte)0x80 : (byte)0x00;
        ks[Win32Native.VK_MBUTTON] = (mkMask & Win32Native.MK_MBUTTON) != 0 ? (byte)0x80 : (byte)0x00;
    }

    private static bool TryResolveClientPoint(
        IntPtr rootHwnd,
        IntPtr capturedTargetHwnd,
        int physX,
        int physY,
        out IntPtr targetHwnd,
        out int clientX,
        out int clientY)
    {
        targetHwnd = IntPtr.Zero;
        clientX = physX;
        clientY = physY;

        if (capturedTargetHwnd != IntPtr.Zero && Win32Native.IsWindow(capturedTargetHwnd))
        {
            var pt = new Win32Native.POINT { X = physX, Y = physY };
            if (Win32Native.ScreenToClient(capturedTargetHwnd, ref pt))
            {
                targetHwnd = capturedTargetHwnd;
                clientX = pt.X;
                clientY = pt.Y;
                return true;
            }
        }

        if (rootHwnd != IntPtr.Zero && Win32Native.IsWindow(rootHwnd))
        {
            targetHwnd = ResolveDeepestChild(rootHwnd, physX, physY, out clientX, out clientY);
            if (targetHwnd != IntPtr.Zero)
                return true;

            var pt = new Win32Native.POINT { X = physX, Y = physY };
            if (Win32Native.ScreenToClient(rootHwnd, ref pt))
            {
                targetHwnd = rootHwnd;
                clientX = pt.X;
                clientY = pt.Y;
                return true;
            }
        }

        return false;
    }

    public static IntPtr ForwardGlassMouseDown(IntPtr rootHwnd, int physX, int physY, int downMsg, int mkButtonsMask)
    {
        if (rootHwnd == IntPtr.Zero || !Win32Native.IsWindow(rootHwnd))
            return IntPtr.Zero;

        if (!TryHitTest(rootHwnd, physX, physY, out int ht) && ht == HTTRANSPARENT)
            return IntPtr.Zero;

        IntPtr hit = Win32Native.WindowFromPoint(new Win32Native.POINT { X = physX, Y = physY });
        if (hit != IntPtr.Zero && hit != rootHwnd && Win32Native.GetAncestor(hit, Win32Native.GA_ROOT) != rootHwnd)
            return IntPtr.Zero;

        if (downMsg == Win32Native.WM_LBUTTONDOWN)
        {
            long exStyle = Win32Native.GetWindowLongPtr(rootHwnd, Win32Native.GWL_EXSTYLE).ToInt64();
            if ((exStyle & Win32Native.WS_EX_NOACTIVATE) == 0)
                Win32Native.SetForegroundWindow(rootHwnd);
        }

        if (!TryResolveClientPoint(rootHwnd, IntPtr.Zero, physX, physY, out IntPtr targetHwnd, out int clientX, out int clientY))
            return IntPtr.Zero;

        byte[] ks = EnsureThreadQueueAndKeyBuffer();
        uint myTid = Win32Native.GetCurrentThreadId();
        uint targetTid = Win32Native.GetWindowThreadProcessId(targetHwnd, out _);
        if (targetTid == 0)
            return IntPtr.Zero;

        bool attached = myTid != targetTid && Win32Native.AttachThreadInput(myTid, targetTid, true);
        try
        {
            IntPtr clientLp = MakeLParam(clientX, clientY);
            Win32Native.SetCapture(targetHwnd);
            Win32Native.SendMessageTimeoutW(targetHwnd, (uint)Win32Native.WM_SETCURSOR, targetHwnd, MakeLParam(Win32Native.HTCLIENT, downMsg), Win32Native.SMTO_ABORTIFHUNG, 35, out _);
            Win32Native.SendMessageTimeoutW(targetHwnd, (uint)Win32Native.WM_MOUSEMOVE, IntPtr.Zero, clientLp, Win32Native.SMTO_ABORTIFHUNG, 35, out _);
            Win32Native.GetKeyboardState(ks);
            ApplyMkButtonsToKeyState(ks, mkButtonsMask);
            Win32Native.SetKeyboardState(ks);
            Win32Native.SendMessageTimeoutW(targetHwnd, (uint)downMsg, new IntPtr(mkButtonsMask), clientLp, Win32Native.SMTO_ABORTIFHUNG, 50, out _);
            return targetHwnd;
        }
        finally
        {
            if (attached)
                Win32Native.AttachThreadInput(myTid, targetTid, false);
        }
    }

    public static void ForwardGlassMouseMove(IntPtr rootHwnd, int physX, int physY, int mkButtonsMask = 0, IntPtr capturedTargetHwnd = default)
    {
        if (!TryResolveClientPoint(rootHwnd, capturedTargetHwnd, physX, physY, out IntPtr targetHwnd, out int clientX, out int clientY))
            return;

        if (mkButtonsMask == 0)
        {
            Win32Native.SendMessageTimeoutW(
                targetHwnd,
                (uint)Win32Native.WM_MOUSEMOVE,
                IntPtr.Zero,
                MakeLParam(clientX, clientY),
                Win32Native.SMTO_ABORTIFHUNG,
                25,
                out _);
            return;
        }

        byte[] ks = EnsureThreadQueueAndKeyBuffer();
        uint myTid = Win32Native.GetCurrentThreadId();
        uint targetTid = Win32Native.GetWindowThreadProcessId(targetHwnd, out _);
        if (targetTid == 0)
            return;

        bool attached = myTid != targetTid && Win32Native.AttachThreadInput(myTid, targetTid, true);
        try
        {
            IntPtr clientLp = MakeLParam(clientX, clientY);
            if (Win32Native.GetCapture() != targetHwnd)
                Win32Native.SetCapture(targetHwnd);
            Win32Native.GetKeyboardState(ks);
            ApplyMkButtonsToKeyState(ks, mkButtonsMask);
            Win32Native.SetKeyboardState(ks);
            Win32Native.SendMessageTimeoutW(targetHwnd, (uint)Win32Native.WM_MOUSEMOVE, new IntPtr(mkButtonsMask), clientLp, Win32Native.SMTO_ABORTIFHUNG, 35, out _);
        }
        finally
        {
            if (attached)
                Win32Native.AttachThreadInput(myTid, targetTid, false);
        }
    }

    public static void ForwardGlassMouseUp(
        IntPtr rootHwnd,
        IntPtr capturedTargetHwnd,
        int physX,
        int physY,
        int upMsg,
        int remainingMkButtonsMask)
    {
        if (!TryResolveClientPoint(rootHwnd, capturedTargetHwnd, physX, physY, out IntPtr targetHwnd, out int clientX, out int clientY))
            return;

        byte[] ks = EnsureThreadQueueAndKeyBuffer();
        uint myTid = Win32Native.GetCurrentThreadId();
        uint targetTid = Win32Native.GetWindowThreadProcessId(targetHwnd, out _);
        if (targetTid == 0)
            return;

        bool attached = myTid != targetTid && Win32Native.AttachThreadInput(myTid, targetTid, true);
        try
        {
            IntPtr clientLp = MakeLParam(clientX, clientY);
            if (Win32Native.GetCapture() != targetHwnd)
                Win32Native.SetCapture(targetHwnd);
            Win32Native.GetKeyboardState(ks);
            ApplyMkButtonsToKeyState(ks, remainingMkButtonsMask);
            Win32Native.SetKeyboardState(ks);
            Win32Native.SendMessageTimeoutW(targetHwnd, (uint)upMsg, new IntPtr(remainingMkButtonsMask), clientLp, Win32Native.SMTO_ABORTIFHUNG, 50, out _);
            if (remainingMkButtonsMask == 0 && Win32Native.GetCapture() == targetHwnd)
                Win32Native.ReleaseCapture();
        }
        finally
        {
            if (attached)
                Win32Native.AttachThreadInput(myTid, targetTid, false);
        }
    }

    private static IntPtr MakeLParam(int low, int high) =>
        new((high << 16) | (low & 0xFFFF));
}
