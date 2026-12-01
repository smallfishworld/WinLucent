using System.Runtime.InteropServices;

namespace WinLucent.Platform.Windows.Startup;

internal static unsafe partial class NativeStartupMethods
{
    public const uint CertQueryObjectFile = 1;
    public const uint CertQueryContentFlagPkcs7SignedEmbedded = 1 << 10;
    public const uint CertQueryFormatFlagBinary = 1 << 1;
    public const uint CertNameSimpleDisplayType = 4;

    [LibraryImport("shell32.dll", EntryPoint = "CommandLineToArgvW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    public static partial nint CommandLineToArgv(string lpCmdLine, out int pNumArgs);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    public static partial nint LocalFree(nint hMem);

    [LibraryImport("crypt32.dll", EntryPoint = "CryptQueryObject", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool CryptQueryObject(
        uint dwObjectType,
        string pvObject,
        uint dwExpectedContentTypeFlags,
        uint dwExpectedFormatTypeFlags,
        uint dwFlags,
        out uint pdwMsgAndCertEncodingType,
        out uint pdwContentType,
        out uint pdwFormatType,
        out nint phCertStore,
        out nint phMsg,
        out nint ppvContext);

    [LibraryImport("crypt32.dll", SetLastError = true)]
    public static partial nint CertEnumCertificatesInStore(nint hCertStore, nint pPrevCertContext);

    [LibraryImport("crypt32.dll", EntryPoint = "CertGetNameStringW", SetLastError = true)]
    public static partial uint CertGetNameString(
        nint pCertContext,
        uint dwType,
        uint dwFlags,
        nint pvTypePara,
        ushort* pszNameString,
        uint cchNameString);

    [LibraryImport("crypt32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool CertFreeCertificateContext(nint pCertContext);

    [LibraryImport("crypt32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool CertCloseStore(nint hCertStore, uint dwFlags);

    [LibraryImport("crypt32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool CryptMsgClose(nint hCryptMsg);
}
