using System.Runtime.InteropServices;

namespace WinLucent.Platform.Windows.Cleanup;

internal static unsafe partial class NativeCleanupMethods
{
    public const uint GenericDelete = 0x00010000;
    public const uint FileReadAttributes = 0x00000080;
    public const uint FileWriteAttributes = 0x00000100;

    public const uint FileShareRead = 0x00000001;
    public const uint FileShareWrite = 0x00000002;
    public const uint FileShareDelete = 0x00000004;

    public const uint OpenExisting = 3;

    public const uint FileAttributeReadOnly = 0x00000001;
    public const uint FileAttributeDirectory = 0x00000010;
    public const uint FileAttributeNormal = 0x00000080;
    public const uint FileAttributeReparsePoint = 0x00000400;
    public const uint FileFlagOpenReparsePoint = 0x00200000;
    public const uint FileFlagBackupSemantics = 0x02000000;

    public const uint InvalidFileAttributes = 0xFFFFFFFF;
    public static readonly nint InvalidHandleValue = -1;

    public const int FileBasicInfoClass = 0;
    public const int FileStandardInfoClass = 1;
    public const int FileDispositionInfoClass = 4;
    public const int FileIdInfoClass = 18;
    public const int FileDispositionInfoExClass = 21;

    public const uint FileDispositionFlagDelete = 0x00000001;
    public const uint FileDispositionFlagPosixSemantics = 0x00000002;
    public const uint FileDispositionFlagIgnoreReadOnly = 0x00000010;

    public const int ErrorSharingViolation = 32;
    public const int ErrorLockViolation = 33;
    public const int ErrorAccessDenied = 5;

    public const uint SherbNoConfirmation = 0x00000001;
    public const uint SherbNoProgressUi = 0x00000002;
    public const uint SherbNoSound = 0x00000004;

    [StructLayout(LayoutKind.Sequential)]
    public struct FileBasicInfo
    {
        public long CreationTime;
        public long LastAccessTime;
        public long LastWriteTime;
        public long ChangeTime;
        public uint FileAttributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct FileStandardInfo
    {
        public long AllocationSize;
        public long EndOfFile;
        public uint NumberOfLinks;
        public byte DeletePending;
        public byte Directory;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct FileIdInfo
    {
        public ulong VolumeSerialNumber;
        public ulong FileIdLow;
        public ulong FileIdHigh;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct FileDispositionInfo
    {
        public byte DeleteFile;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct FileDispositionInfoEx
    {
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    public struct ShQueryRbInfo
    {
        public uint CbSize;
        public long Size;
        public long NumItems;
    }

    [LibraryImport("kernel32.dll", EntryPoint = "GetFileAttributesW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    public static partial uint GetFileAttributes(string lpFileName);

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    public static partial nint CreateFile(
        string lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        nint lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        nint hTemplateFile);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GetFileInformationByHandleEx(
        nint hFile,
        int fileInformationClass,
        void* lpFileInformation,
        uint dwBufferSize);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool SetFileInformationByHandle(
        nint hFile,
        int fileInformationClass,
        void* lpFileInformation,
        uint dwBufferSize);

    [LibraryImport("kernel32.dll", EntryPoint = "RemoveDirectoryW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool RemoveDirectory(string lpPathName);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool CloseHandle(nint hObject);

    [LibraryImport("shell32.dll", EntryPoint = "SHQueryRecycleBinW", StringMarshalling = StringMarshalling.Utf16)]
    public static partial int SHQueryRecycleBin(string? pszRootPath, ref ShQueryRbInfo pSHQueryRBInfo);

    [LibraryImport("shell32.dll", EntryPoint = "SHEmptyRecycleBinW", StringMarshalling = StringMarshalling.Utf16)]
    public static partial int SHEmptyRecycleBin(nint hwnd, string? pszRootPath, uint dwFlags);
}
