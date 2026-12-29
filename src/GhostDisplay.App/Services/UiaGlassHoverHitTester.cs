using System.Windows;
using System.Windows.Automation;
using GhostDisplay.Core.Logic;
using GhostDisplay.Core.Models;
using GhostDisplay.Core.Native;
using UiaElement = System.Windows.Automation.AutomationElement;
using UiaCondition = System.Windows.Automation.Condition;

namespace GhostDisplay.App.Services;

public sealed class UiaGlassHoverHitTester : IGlassHoverHitTester
{
    private const int MaxDescendantInspectCount = 450;
    private const long CacheValidityMs = 750;

    private readonly object _cacheLock = new();
    private readonly uint _ownPid = (uint)Environment.ProcessId;
    private IntPtr _cachedHwnd;
    private MonitorRect _cachedWindowRect;
    private long _cachedAtMs;
    private List<(MonitorRect Rect, GlassCursorKind Kind, long Area)> _cachedElements = new();

    public GlassCursorKind ProbeCursorKind(IntPtr targetHwnd, uint targetPid, int physX, int physY)
    {
        if (targetHwnd == IntPtr.Zero ||
            !Win32Native.IsWindow(targetHwnd) ||
            !Win32Native.IsWindowVisible(targetHwnd))
        {
            return GlassCursorKind.Default;
        }

        if (!IsTargetTopInteractiveAtPoint(targetHwnd, targetPid, physX, physY, out var targetRect))
            return GlassCursorKind.Default;

        try
        {
            var elements = GetOrRefreshInteractiveElements(targetHwnd, targetRect);
            for (int i = 0; i < elements.Count; i++)
            {
                if (elements[i].Rect.Contains(physX, physY))
                    return elements[i].Kind;
            }
            return GlassCursorKind.Default;
        }
        catch
        {
            return GlassCursorKind.Default;
        }
    }

    private bool IsTargetTopInteractiveAtPoint(
        IntPtr targetHwnd,
        uint targetPid,
        int physX,
        int physY,
        out MonitorRect targetRect)
    {
        if (!Win32Native.GetWindowRect(targetHwnd, out var wr))
        {
            targetRect = default;
            return false;
        }

        targetRect = new MonitorRect(wr.Left, wr.Top, wr.Width, wr.Height);
        if (targetRect.IsEmpty || !targetRect.Contains(physX, physY))
            return false;

        IntPtr cur = targetHwnd;
        for (int hop = 0; hop < 64; hop++)
        {
            IntPtr prev = Win32Native.GetWindow(cur, Win32Native.GW_HWNDPREV);
            if (prev == IntPtr.Zero)
                break;
            cur = prev;

            if (!Win32Native.IsWindowVisible(prev) || Win32Native.IsWindowCloaked(prev))
                continue;

            Win32Native.GetWindowThreadProcessId(prev, out uint prevPid);
            if (prevPid == 0 || prevPid == _ownPid || (targetPid != 0 && prevPid == targetPid))
                continue;

            long prevEx = Win32Native.GetWindowLongPtr(prev, Win32Native.GWL_EXSTYLE).ToInt64();
            if ((prevEx & Win32Native.WS_EX_TRANSPARENT) != 0)
                continue;

            if (Win32Native.GetWindowRect(prev, out var pwr))
            {
                var prevRect = new MonitorRect(pwr.Left, pwr.Top, pwr.Width, pwr.Height);
                if (!prevRect.IsEmpty && prevRect.Contains(physX, physY))
                    return false;
            }
        }

        return true;
    }

    private List<(MonitorRect Rect, GlassCursorKind Kind, long Area)> GetOrRefreshInteractiveElements(
        IntPtr targetHwnd,
        MonitorRect targetRect)
    {
        long nowMs = Environment.TickCount64;
        lock (_cacheLock)
        {
            if (_cachedHwnd == targetHwnd &&
                _cachedWindowRect == targetRect &&
                (nowMs - _cachedAtMs) >= 0 &&
                (nowMs - _cachedAtMs) < CacheValidityMs)
            {
                return _cachedElements;
            }
        }

        var refreshed = BuildInteractiveElementsSnapshot(targetHwnd);
        lock (_cacheLock)
        {
            _cachedHwnd = targetHwnd;
            _cachedWindowRect = targetRect;
            _cachedAtMs = Environment.TickCount64;
            _cachedElements = refreshed;
            return _cachedElements;
        }
    }

    private static List<(MonitorRect Rect, GlassCursorKind Kind, long Area)> BuildInteractiveElementsSnapshot(IntPtr targetHwnd)
    {
        var list = new List<(MonitorRect Rect, GlassCursorKind Kind, long Area)>();
        var root = UiaElement.FromHandle(targetHwnd);
        if (root == null)
            return list;

        var descendants = root.FindAll(TreeScope.Descendants, UiaCondition.TrueCondition);
        int inspectCount = Math.Min(descendants.Count, MaxDescendantInspectCount);

        for (int i = 0; i < inspectCount; i++)
        {
            var d = descendants[i];
            int controlTypeId;
            string? className;
            string? itemType;
            Rect rect;

            try
            {
                var cur = d.Current;
                rect = cur.BoundingRectangle;
                if (rect.IsEmpty ||
                    double.IsNaN(rect.Width) || double.IsNaN(rect.Height) ||
                    double.IsInfinity(rect.Width) || double.IsInfinity(rect.Height) ||
                    rect.Width <= 0 || rect.Height <= 0)
                {
                    continue;
                }
                controlTypeId = cur.ControlType?.Id ?? 0;
                className = cur.ClassName;
                itemType = cur.ItemType;
            }
            catch
            {
                continue;
            }

            if (controlTypeId == 50032)
                continue;

            var kind = ClassifySingleElement(d, controlTypeId, className, itemType);
            if (kind == GlassCursorKind.Default)
                continue;

            var bounds = new MonitorRect(
                (int)Math.Floor(rect.X),
                (int)Math.Floor(rect.Y),
                Math.Max(1, (int)Math.Ceiling(rect.Width)),
                Math.Max(1, (int)Math.Ceiling(rect.Height)));
            list.Add((bounds, kind, bounds.Area));
        }

        list.Sort((a, b) =>
        {
            int areaCmp = a.Area.CompareTo(b.Area);
            if (areaCmp != 0)
                return areaCmp;

            int prioA = a.Kind == GlassCursorKind.IBeam ? 0 : 1;
            int prioB = b.Kind == GlassCursorKind.IBeam ? 0 : 1;
            return prioA.CompareTo(prioB);
        });
        return list;
    }

    private static GlassCursorKind ClassifySingleElement(
        UiaElement element,
        int controlTypeId,
        string? className,
        string? itemType)
    {
        bool canInvoke = GetBoolProperty(element, UiaElement.IsInvokePatternAvailableProperty);
        bool canToggle = GetBoolProperty(element, UiaElement.IsTogglePatternAvailableProperty);
        bool canSelect = GetBoolProperty(element, UiaElement.IsSelectionItemPatternAvailableProperty);
        bool canExpand = GetBoolProperty(element, UiaElement.IsExpandCollapsePatternAvailableProperty);
        bool canRange = GetBoolProperty(element, UiaElement.IsRangeValuePatternAvailableProperty);

        bool isEditableText = false;
        if (controlTypeId is 50004 or 50030)
        {
            bool hasValue = GetBoolProperty(element, UiaElement.IsValuePatternAvailableProperty);
            if (hasValue)
            {
                bool isReadOnly = GetBoolProperty(element, ValuePattern.IsReadOnlyProperty);
                isEditableText = !isReadOnly;
            }
            else if (controlTypeId == 50004)
            {
                isEditableText = true;
            }
        }

        return GlassCursorClassificationMath.ClassifyControl(
            controlTypeId,
            canInvoke,
            canToggle,
            canSelect,
            canExpand,
            canRange,
            isEditableText,
            className,
            itemType);
    }

    private static bool GetBoolProperty(UiaElement element, AutomationProperty prop)
    {
        try
        {
            object val = element.GetCurrentPropertyValue(prop, ignoreDefaultValue: false);
            return val is bool b && b;
        }
        catch
        {
            return false;
        }
    }
}
