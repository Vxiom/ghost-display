using System.Runtime.InteropServices;
using GhostDisplay.Core.Native;

namespace GhostDisplay.Core.Services;

public sealed record NativeProcessSample(
    int Pid,
    int ParentPid,
    string Name,
    long CreateTimeFileTime,
    ulong WorkingSetBytes,
    ulong PrivateBytes,
    ulong KernelAndUserTime100Ns,
    ulong IoTransferBytes,
    uint SessionId);

/// <summary>
/// Single-syscall OS process enumerator via NtQuerySystemInformation(SystemProcessInformation).
/// Replaces expensive per-process WMI/Process.GetProcesses() snapshots with one kernel buffer read.
/// </summary>
public sealed class NativeProcessSampler : IDisposable
{
    private readonly object _gate = new();
    private IntPtr _buffer = IntPtr.Zero;
    private uint _bufferSize = 512 * 1024;
    private bool _disposed;

    public NativeProcessSampler()
    {
        _buffer = Marshal.AllocHGlobal((int)_bufferSize);
    }

    public IReadOnlyList<NativeProcessSample> SampleAll()
    {
        if (IntPtr.Size != 8)
            throw new PlatformNotSupportedException("NativeProcessSampler x64 offsets require a 64-bit process.");

        lock (_gate)
        {
            if (_disposed)
                return Array.Empty<NativeProcessSample>();

            int status = -1;
            uint returnedLength = 0;
            for (int attempt = 0; attempt < 6; attempt++)
            {
                status = Win32Native.NtQuerySystemInformation(
                    Win32Native.SystemProcessInformation,
                    _buffer,
                    _bufferSize,
                    out returnedLength);

                if (status == 0)
                    break;

                if (status != Win32Native.STATUS_INFO_LENGTH_MISMATCH)
                    return Array.Empty<NativeProcessSample>();

                uint newSize = Math.Max(_bufferSize * 2, returnedLength + 64 * 1024);
                IntPtr next = Marshal.AllocHGlobal((int)newSize);
                Marshal.FreeHGlobal(_buffer);
                _buffer = next;
                _bufferSize = newSize;
            }

            if (status != 0)
                return Array.Empty<NativeProcessSample>();

            return ParseBuffer(_buffer, _bufferSize);
        }
    }

    private static List<NativeProcessSample> ParseBuffer(IntPtr basePtr, uint capacity)
    {
        var results = new List<NativeProcessSample>(256);
        long offset = 0;

        while (offset >= 0 && offset + 0x100 <= capacity)
        {
            IntPtr entry = IntPtr.Add(basePtr, (int)offset);
            uint nextOffset = unchecked((uint)Marshal.ReadInt32(entry, 0x000));

            long createTime = Marshal.ReadInt64(entry, 0x020);
            ulong userTime = unchecked((ulong)Marshal.ReadInt64(entry, 0x028));
            ulong kernelTime = unchecked((ulong)Marshal.ReadInt64(entry, 0x030));

            ushort nameLenBytes = unchecked((ushort)Marshal.ReadInt16(entry, 0x038));
            IntPtr nameBufPtr = Marshal.ReadIntPtr(entry, 0x040);

            int pid = unchecked((int)Marshal.ReadIntPtr(entry, 0x050).ToInt64());
            int parentPid = unchecked((int)Marshal.ReadIntPtr(entry, 0x058).ToInt64());
            uint sessionId = unchecked((uint)Marshal.ReadInt32(entry, 0x064));

            ulong workingSet = unchecked((ulong)Marshal.ReadInt64(entry, 0x090));
            ulong privateBytes = unchecked((ulong)Marshal.ReadInt64(entry, 0x0B8));

            ulong readXfer = unchecked((ulong)Marshal.ReadInt64(entry, 0x0E8));
            ulong writeXfer = unchecked((ulong)Marshal.ReadInt64(entry, 0x0F0));
            ulong otherXfer = unchecked((ulong)Marshal.ReadInt64(entry, 0x0F8));

            string name = "System";
            if (pid > 0 && nameLenBytes > 0 && nameBufPtr != IntPtr.Zero)
            {
                int charCount = Math.Min(nameLenBytes / 2, 260);
                string raw = Marshal.PtrToStringUni(nameBufPtr, charCount) ?? string.Empty;
                if (raw.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                    raw = raw[..^4];
                if (!string.IsNullOrWhiteSpace(raw))
                    name = raw;
            }
            else if (pid == 0)
            {
                name = "Idle";
            }

            results.Add(new NativeProcessSample(
                Pid: pid,
                ParentPid: parentPid,
                Name: name,
                CreateTimeFileTime: createTime,
                WorkingSetBytes: workingSet,
                PrivateBytes: privateBytes,
                KernelAndUserTime100Ns: kernelTime + userTime,
                IoTransferBytes: readXfer + writeXfer + otherXfer,
                SessionId: sessionId));

            if (nextOffset == 0)
                break;

            offset += nextOffset;
        }

        return results;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            if (_buffer != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(_buffer);
                _buffer = IntPtr.Zero;
            }
        }
    }
}
