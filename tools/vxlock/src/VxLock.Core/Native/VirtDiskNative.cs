using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

namespace VxLock.Core.Native;

public static class VirtDiskNative
{
    private const string VirtDiskDll = "virtdisk.dll";

    // VIRTUAL_STORAGE_TYPE
    [StructLayout(LayoutKind.Sequential)]
    private struct VIRTUAL_STORAGE_TYPE
    {
        public uint DeviceId; // 0 = Unknown, 1 = ISO, 2 = VHD, 3 = VHDX
        public Guid VendorId; // {EC984AEC-A0F9-47e9-901F-71415A66345B}
    }

    private static readonly Guid VIRTUAL_STORAGE_TYPE_VENDOR_MICROSOFT =
        new Guid("EC984AEC-A0F9-47e9-901F-71415A66345B");

    private const uint VIRTUAL_STORAGE_TYPE_DEVICE_VHDX = 3;

    // OPEN_VIRTUAL_DISK_PARAMETERS
    [StructLayout(LayoutKind.Sequential)]
    private struct OPEN_VIRTUAL_DISK_PARAMETERS_V1
    {
        public uint Version; // 1
        public uint RWDepth; // 1
    }

    // ATTACH_VIRTUAL_DISK_PARAMETERS
    [StructLayout(LayoutKind.Sequential)]
    private struct ATTACH_VIRTUAL_DISK_PARAMETERS_V1
    {
        public uint Version; // 1
    }

    [Flags]
    private enum VIRTUAL_DISK_ACCESS_MASK : uint
    {
        VIRTUAL_DISK_ACCESS_NONE = 0x00000000,
        VIRTUAL_DISK_ACCESS_ATTACH_RO = 0x00010000,
        VIRTUAL_DISK_ACCESS_ATTACH_RW = 0x00020000,
        VIRTUAL_DISK_ACCESS_DETACH = 0x00040000,
        VIRTUAL_DISK_ACCESS_GET_INFO = 0x00080000,
        VIRTUAL_DISK_ACCESS_CREATE_SNAPSHOT = 0x00100000,
        VIRTUAL_DISK_ACCESS_ALL = 0x003F0000
    }

    [Flags]
    private enum OPEN_VIRTUAL_DISK_FLAG : uint
    {
        OPEN_VIRTUAL_DISK_FLAG_NONE = 0x00000000,
        OPEN_VIRTUAL_DISK_FLAG_NO_PARENTS = 0x00000001,
        OPEN_VIRTUAL_DISK_FLAG_BLANK_FILE = 0x00000002,
        OPEN_VIRTUAL_DISK_FLAG_BOOT_DRIVE = 0x00000004
    }

    [Flags]
    private enum ATTACH_VIRTUAL_DISK_FLAG : uint
    {
        ATTACH_VIRTUAL_DISK_FLAG_NONE = 0x00000000,
        ATTACH_VIRTUAL_DISK_FLAG_READ_ONLY = 0x00000001,
        ATTACH_VIRTUAL_DISK_FLAG_NO_DRIVE_LETTER = 0x00000002,
        ATTACH_VIRTUAL_DISK_FLAG_PERMANENT_LIFETIME = 0x00000004,
        ATTACH_VIRTUAL_DISK_FLAG_NO_LOCAL_HOST = 0x00000008
    }

    [Flags]
    private enum DETACH_VIRTUAL_DISK_FLAG : uint
    {
        DETACH_VIRTUAL_DISK_FLAG_NONE = 0x00000000
    }

    [DllImport(VirtDiskDll, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint OpenVirtualDisk(
        ref VIRTUAL_STORAGE_TYPE VirtualStorageType,
        string Path,
        VIRTUAL_DISK_ACCESS_MASK VirtualDiskAccessMask,
        OPEN_VIRTUAL_DISK_FLAG Flags,
        ref OPEN_VIRTUAL_DISK_PARAMETERS_V1 Parameters,
        out IntPtr Handle);

    [DllImport(VirtDiskDll, SetLastError = true)]
    private static extern uint AttachVirtualDisk(
        IntPtr VirtualDiskHandle,
        IntPtr SecurityDescriptor,
        ATTACH_VIRTUAL_DISK_FLAG Flags,
        uint ProviderSpecificFlags,
        ref ATTACH_VIRTUAL_DISK_PARAMETERS_V1 Parameters,
        IntPtr Overlapped);

    [DllImport(VirtDiskDll, SetLastError = true)]
    private static extern uint DetachVirtualDisk(
        IntPtr VirtualDiskHandle,
        DETACH_VIRTUAL_DISK_FLAG Flags,
        uint ProviderSpecificFlags);

    [DllImport(VirtDiskDll, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetVirtualDiskPhysicalPath(
        IntPtr VirtualDiskHandle,
        ref uint DiskPathSizeInBytes,
        StringBuilder DiskPath);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);

    private const uint ERROR_SUCCESS = 0;

    public static string Mount(string vhdxPath, bool readOnly = false)
    {
        string fullPath = Path.GetFullPath(vhdxPath);

        var storageType = new VIRTUAL_STORAGE_TYPE
        {
            DeviceId = VIRTUAL_STORAGE_TYPE_DEVICE_VHDX,
            VendorId = VIRTUAL_STORAGE_TYPE_VENDOR_MICROSOFT
        };

        var openParams = new OPEN_VIRTUAL_DISK_PARAMETERS_V1
        {
            Version = 1,
            RWDepth = 1
        };

        var accessMask = readOnly
            ? VIRTUAL_DISK_ACCESS_MASK.VIRTUAL_DISK_ACCESS_ATTACH_RO | VIRTUAL_DISK_ACCESS_MASK.VIRTUAL_DISK_ACCESS_GET_INFO
            : VIRTUAL_DISK_ACCESS_MASK.VIRTUAL_DISK_ACCESS_ATTACH_RW | VIRTUAL_DISK_ACCESS_MASK.VIRTUAL_DISK_ACCESS_GET_INFO;

        uint status = OpenVirtualDisk(
            ref storageType,
            fullPath,
            accessMask,
            OPEN_VIRTUAL_DISK_FLAG.OPEN_VIRTUAL_DISK_FLAG_NONE,
            ref openParams,
            out IntPtr handle);

        if (status != ERROR_SUCCESS)
            throw CreateWin32Exception(status, "打开虚拟磁盘失败");

        try
        {
            var attachParams = new ATTACH_VIRTUAL_DISK_PARAMETERS_V1 { Version = 1 };
            var attachFlags = ATTACH_VIRTUAL_DISK_FLAG.ATTACH_VIRTUAL_DISK_FLAG_NONE;
            if (readOnly) attachFlags |= ATTACH_VIRTUAL_DISK_FLAG.ATTACH_VIRTUAL_DISK_FLAG_READ_ONLY;

            status = AttachVirtualDisk(handle, IntPtr.Zero, attachFlags, 0, ref attachParams, IntPtr.Zero);
            if (status != ERROR_SUCCESS)
                throw CreateWin32Exception(status, "挂载虚拟磁盘失败");

            // 获取物理驱动器路径 (如 \\.\PhysicalDrive2)
            uint bufferSize = 512;
            var pathBuilder = new StringBuilder((int)bufferSize);
            GetVirtualDiskPhysicalPath(handle, ref bufferSize, pathBuilder);
            return pathBuilder.ToString();
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    public static void Unmount(string vhdxPath)
    {
        string fullPath = Path.GetFullPath(vhdxPath);

        var storageType = new VIRTUAL_STORAGE_TYPE
        {
            DeviceId = VIRTUAL_STORAGE_TYPE_DEVICE_VHDX,
            VendorId = VIRTUAL_STORAGE_TYPE_VENDOR_MICROSOFT
        };

        var openParams = new OPEN_VIRTUAL_DISK_PARAMETERS_V1
        {
            Version = 1,
            RWDepth = 1
        };

        uint status = OpenVirtualDisk(
            ref storageType,
            fullPath,
            VIRTUAL_DISK_ACCESS_MASK.VIRTUAL_DISK_ACCESS_DETACH,
            OPEN_VIRTUAL_DISK_FLAG.OPEN_VIRTUAL_DISK_FLAG_NONE,
            ref openParams,
            out IntPtr handle);

        if (status != ERROR_SUCCESS)
            throw CreateWin32Exception(status, "打开虚拟磁盘进行卸载失败");

        try
        {
            status = DetachVirtualDisk(handle, DETACH_VIRTUAL_DISK_FLAG.DETACH_VIRTUAL_DISK_FLAG_NONE, 0);
            if (status != ERROR_SUCCESS)
                throw CreateWin32Exception(status, "卸载虚拟磁盘失败");
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    private static Win32Exception CreateWin32Exception(uint errorCode, string operation)
    {
        string friendlyDesc = errorCode switch
        {
            1314 => "客户端未持有必需的特权 (ERROR_PRIVILEGE_NOT_HELD)。挂载虚拟磁盘属于底层硬件设备操作，需要 Windows 管理员权限！请以管理员身份运行终端或使用 sudo 执行。",
            5 => "访问被拒绝 (ERROR_ACCESS_DENIED)。请检查文件权限或确保终端具备管理员身份。",
            32 => "文件正被另一个程序占用 (ERROR_SHARING_VIOLATION)。该虚拟磁盘可能已被系统挂载或处于只读独占状态。",
            2 => "系统找不到指定的文件 (ERROR_FILE_NOT_FOUND)。",
            _ => $"Win32 错误代码 {errorCode}"
        };

        return new Win32Exception((int)errorCode, $"{operation}: {friendlyDesc}");
    }
}
