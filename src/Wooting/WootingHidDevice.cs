using Microsoft.Win32.SafeHandles;
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;

namespace Dynamic_Lighting_Key_Indicator
{
    // Access to a Wooting keyboard's configuration HID interface, through hid.dll and kernel32.dll.
    // Both are only loaded from System32, because of the DefaultDllImportSearchPaths attribute in GlobalDefinitions.cs
    internal sealed class WootingHidDevice : IDisposable
    {
        // Vendor ID of current Wooting keyboards, and the usage pages of their configuration interface (the same values the Wooting RGB SDK uses)
        public const ushort VendorId = 0x31E3;
        public const ushort UsagePageD0DA = 0x1337; // Boards using the "D0 DA" protocol
        public const ushort UsagePageD1DA = 0xFF55; // Boards using the "D1 DA" protocol (newer firmware)

        // Device watcher selector for HID interfaces with Wooting's vendor ID and one of the configuration usage pages.
        // The GUID is the HID device interface class. 12771 = 0x31E3, 4919 = 0x1337, 65365 = 0xFF55
        public const string DeviceSelector =
            "System.Devices.InterfaceClassGuid:=\"{4D1E55B2-F16F-11CF-88CB-001111000030}\" AND " +
            "System.Devices.InterfaceEnabled:=System.StructuredQueryType.Boolean#True AND " +
            "System.DeviceInterface.Hid.VendorId:=12771 AND " +
            "(System.DeviceInterface.Hid.UsagePage:=4919 OR System.DeviceInterface.Hid.UsagePage:=65365)";

        private const int WriteTimeoutMs = 1000;

        public bool UsesD1DA { get; }
        public int InputReportLength { get; }
        public int OutputReportLength { get; }
        public int FeatureReportLength { get; }
        public IReadOnlyList<(byte ReportId, int Size)> OutputReportSizes { get; } // Data size of each numbered output report

        private readonly SafeFileHandle _handle;
        private readonly ManualResetEvent _ioEvent = new(false);
        private readonly IntPtr _overlapped; // OVERLAPPED struct in unmanaged memory, so it doesn't move during I/O
        private IntPtr _ioBuffer = IntPtr.Zero;
        private int _ioBufferSize = 0;

        private WootingHidDevice(SafeFileHandle handle, HIDP_CAPS caps, List<(byte, int)> outputReportSizes)
        {
            _handle = handle;
            UsesD1DA = caps.UsagePage == UsagePageD1DA;
            InputReportLength = caps.InputReportByteLength;
            OutputReportLength = caps.OutputReportByteLength;
            FeatureReportLength = caps.FeatureReportByteLength;
            OutputReportSizes = outputReportSizes;
            _overlapped = Marshal.AllocHGlobal(Marshal.SizeOf<OVERLAPPED>());
        }

        // Opens the interface at a device path (the device watcher's device ID). Returns null if it can't be opened or isn't a configuration interface
        public static WootingHidDevice? Open(string devicePath)
        {
            SafeFileHandle handle = CreateFileW(devicePath, GENERIC_READ | GENERIC_WRITE, FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING, FILE_FLAG_OVERLAPPED, IntPtr.Zero);
            if (handle.IsInvalid)
            {
                Logging.WriteDebug($"Wooting: Could not open the HID interface. Error: {Marshal.GetLastWin32Error()}");
                handle.Dispose();
                return null;
            }

            if (!HidD_GetPreparsedData(handle, out IntPtr preparsedData))
            {
                Logging.WriteDebug($"Wooting: Could not get the HID interface's preparsed data. Error: {Marshal.GetLastWin32Error()}");
                handle.Dispose();
                return null;
            }

            try
            {
                if (HidP_GetCaps(preparsedData, out HIDP_CAPS caps) != HIDP_STATUS_SUCCESS
                    || (caps.UsagePage != UsagePageD0DA && caps.UsagePage != UsagePageD1DA))
                {
                    Logging.WriteDebug("Wooting: The HID interface is not a Wooting configuration interface.");
                    handle.Dispose();
                    return null;
                }

                Logging.WriteDebug($"Wooting: Opened interface. Usage page: 0x{caps.UsagePage:X4}, input: {caps.InputReportByteLength}, output: {caps.OutputReportByteLength}, feature: {caps.FeatureReportByteLength}");
                return new WootingHidDevice(handle, caps, GetOutputReportSizes(preparsedData, caps.NumberOutputValueCaps));
            }
            finally
            {
                HidD_FreePreparsedData(preparsedData);
            }
        }

        // Adds up the size of each numbered output report from the report descriptor, to choose a report that fits a message
        private static List<(byte, int)> GetOutputReportSizes(IntPtr preparsedData, ushort valueCapsCount)
        {
            List<(byte ReportId, int Size)> sizes = [];
            if (valueCapsCount == 0)
                return sizes;

            const int ValueCapsSize = 72; // sizeof(HIDP_VALUE_CAPS). Only ReportID (offset 2), BitSize (offset 18) and ReportCount (offset 20) are read
            IntPtr buffer = Marshal.AllocHGlobal(ValueCapsSize * valueCapsCount);
            try
            {
                ushort count = valueCapsCount;
                if (HidP_GetValueCaps(HidP_Output, buffer, ref count, preparsedData) != HIDP_STATUS_SUCCESS)
                    return sizes;

                for (int i = 0; i < count; i++)
                {
                    IntPtr entry = buffer + (i * ValueCapsSize);
                    byte reportId = Marshal.ReadByte(entry, 2);
                    int bytes = (ushort)Marshal.ReadInt16(entry, 18) * (ushort)Marshal.ReadInt16(entry, 20) / 8;

                    int existing = sizes.FindIndex(s => s.ReportId == reportId);
                    if (existing >= 0)
                        sizes[existing] = (reportId, sizes[existing].Size + bytes);
                    else
                        sizes.Add((reportId, bytes));
                }
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }

            sizes.Sort();
            return sizes;
        }

        // The report must be FeatureReportLength bytes, starting with the report ID
        public bool SendFeatureReport(byte[] report)
        {
            return HidD_SetFeature(_handle, report, report.Length);
        }

        // The report must be OutputReportLength bytes, starting with the report ID
        public bool WriteOutputReport(byte[] report)
        {
            return OverlappedIo(write: true, report, WriteTimeoutMs) == report.Length;
        }

        // Reads one input report into a buffer of InputReportLength bytes. Returns the number of bytes read, 0 if it timed out, or -1 on an error
        public int ReadInputReport(byte[] buffer, int timeoutMs)
        {
            if (InputReportLength == 0)
                return 0;
            return OverlappedIo(write: false, buffer, timeoutMs);
        }

        // Discards input reports that haven't been read yet
        public void FlushInput()
        {
            HidD_FlushQueue(_handle);
        }

        // Runs one overlapped read or write with a timeout. Returns the number of bytes transferred, 0 if it timed out, or -1 on an error
        private int OverlappedIo(bool write, byte[] data, int timeoutMs)
        {
            int length = data.Length;
            if (length > _ioBufferSize)
            {
                if (_ioBuffer != IntPtr.Zero)
                    Marshal.FreeHGlobal(_ioBuffer);
                _ioBuffer = Marshal.AllocHGlobal(length);
                _ioBufferSize = length;
            }

            if (write)
                Marshal.Copy(data, 0, _ioBuffer, length);

            _ioEvent.Reset();
            Marshal.StructureToPtr(new OVERLAPPED { hEvent = _ioEvent.SafeWaitHandle.DangerousGetHandle() }, _overlapped, false);

            bool completed = write
                ? WriteFile(_handle, _ioBuffer, (uint)length, IntPtr.Zero, _overlapped)
                : ReadFile(_handle, _ioBuffer, (uint)length, IntPtr.Zero, _overlapped);

            if (!completed)
            {
                if (Marshal.GetLastWin32Error() != ERROR_IO_PENDING)
                    return -1;

                if (!_ioEvent.WaitOne(timeoutMs))
                {
                    // Cancel, then wait for the cancellation to finish so the buffer and OVERLAPPED struct can be reused
                    CancelIoEx(_handle, _overlapped);
                    GetOverlappedResult(_handle, _overlapped, out _, true);
                    return 0;
                }
            }

            if (!GetOverlappedResult(_handle, _overlapped, out uint transferred, false))
                return -1;

            if (!write)
                Marshal.Copy(_ioBuffer, data, 0, (int)Math.Min(transferred, (uint)length));

            return (int)transferred;
        }

        public void Dispose()
        {
            _handle.Dispose();
            _ioEvent.Dispose();
            Marshal.FreeHGlobal(_overlapped);
            if (_ioBuffer != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(_ioBuffer);
                _ioBuffer = IntPtr.Zero;
            }
        }

        // ------------------------------------------ Windows API ------------------------------------------

        private const uint GENERIC_READ = 0x80000000;
        private const uint GENERIC_WRITE = 0x40000000;
        private const uint FILE_SHARE_READ = 0x00000001;
        private const uint FILE_SHARE_WRITE = 0x00000002;
        private const uint OPEN_EXISTING = 3;
        private const uint FILE_FLAG_OVERLAPPED = 0x40000000;
        private const int ERROR_IO_PENDING = 997;
        private const int HIDP_STATUS_SUCCESS = 0x00110000;
        private const int HidP_Output = 1;

        [StructLayout(LayoutKind.Sequential)]
        private struct OVERLAPPED
        {
            public IntPtr Internal;
            public IntPtr InternalHigh;
            public uint Offset;
            public uint OffsetHigh;
            public IntPtr hEvent;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct HIDP_CAPS
        {
            public ushort Usage;
            public ushort UsagePage;
            public ushort InputReportByteLength;
            public ushort OutputReportByteLength;
            public ushort FeatureReportByteLength;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 17)]
            public ushort[] Reserved;
            public ushort NumberLinkCollectionNodes;
            public ushort NumberInputButtonCaps;
            public ushort NumberInputValueCaps;
            public ushort NumberInputDataIndices;
            public ushort NumberOutputButtonCaps;
            public ushort NumberOutputValueCaps;
            public ushort NumberOutputDataIndices;
            public ushort NumberFeatureButtonCaps;
            public ushort NumberFeatureValueCaps;
            public ushort NumberFeatureDataIndices;
        }

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern SafeFileHandle CreateFileW(string lpFileName, uint dwDesiredAccess, uint dwShareMode, IntPtr lpSecurityAttributes, uint dwCreationDisposition, uint dwFlagsAndAttributes, IntPtr hTemplateFile);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool WriteFile(SafeFileHandle hFile, IntPtr lpBuffer, uint nNumberOfBytesToWrite, IntPtr lpNumberOfBytesWritten, IntPtr lpOverlapped);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool ReadFile(SafeFileHandle hFile, IntPtr lpBuffer, uint nNumberOfBytesToRead, IntPtr lpNumberOfBytesRead, IntPtr lpOverlapped);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetOverlappedResult(SafeFileHandle hFile, IntPtr lpOverlapped, out uint lpNumberOfBytesTransferred, bool bWait);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CancelIoEx(SafeFileHandle hFile, IntPtr lpOverlapped);

        // The hid.dll functions return BOOLEAN, which is one byte
        [DllImport("hid.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.U1)]
        private static extern bool HidD_GetPreparsedData(SafeFileHandle hidDeviceObject, out IntPtr preparsedData);

        [DllImport("hid.dll")]
        [return: MarshalAs(UnmanagedType.U1)]
        private static extern bool HidD_FreePreparsedData(IntPtr preparsedData);

        [DllImport("hid.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.U1)]
        private static extern bool HidD_SetFeature(SafeFileHandle hidDeviceObject, byte[] reportBuffer, int reportBufferLength);

        [DllImport("hid.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.U1)]
        private static extern bool HidD_FlushQueue(SafeFileHandle hidDeviceObject);

        [DllImport("hid.dll")]
        private static extern int HidP_GetCaps(IntPtr preparsedData, out HIDP_CAPS capabilities);

        [DllImport("hid.dll")]
        private static extern int HidP_GetValueCaps(int reportType, IntPtr valueCaps, ref ushort valueCapsLength, IntPtr preparsedData);
    }
}
