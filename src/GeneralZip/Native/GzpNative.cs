using System;
using System.Runtime.InteropServices;
using System.Text;

namespace GeneralZip.Native;

/// <summary>原生核心导出函数绑定。</summary>
internal static class GzpNative
{
    public const string LibName = "generalzip_native";

    public const int GzpOk = 0;
    public const int GzpErrIo = -1;
    public const int GzpErrFormat = -2;
    public const int GzpErrPassword = -3;
    public const int GzpErrNotFound = -4;
    public const int GzpErrUnsupported = -5;
    public const int GzpErrPanic = -6;
    public const int GzpErrArg = -7;
    public const int GzpErrBuffer = -8;

    public delegate void ProgressCallback(nuint done, nuint total, IntPtr userData);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    public delegate void ProgressCallbackStd(nuint done, nuint total, IntPtr userData);

    // ---------- 基础 ----------

    [DllImport(LibName, CallingConvention = CallingConvention.Winapi)]
    public static extern IntPtr gzp_version();

    [DllImport(LibName, CallingConvention = CallingConvention.Winapi)]
    public static extern uint gzp_capabilities();

    [DllImport(LibName, CallingConvention = CallingConvention.Winapi)]
    public static extern int gzp_sm2_decrypt(
        byte[] privateKey,
        uint privateKeyLength,
        byte[] ciphertext,
        uint ciphertextLength,
        byte[] output,
        uint outputCapacity,
        out uint outputLength);

    [DllImport(LibName, CallingConvention = CallingConvention.Winapi)]
    public static extern void gzp_free(IntPtr ptr);

    public static string LastError()
    {
        var buf = new byte[1024];
        int len;
        do
        {
            len = gzp_last_error(buf, (uint)buf.Length);
        }
        while (false);

        return len > 0 ? Encoding.UTF8.GetString(buf, 0, len) : "unknown native error";
    }

    [DllImport(LibName, CallingConvention = CallingConvention.Winapi)]
    public static extern int gzp_last_error(byte[] buffer, uint capacity);

    // ---------- 7z ----------

    [DllImport(LibName, CallingConvention = CallingConvention.Winapi)]
    public static extern int gzp_7z_list_json(
        byte[] path, byte[]? password, uint passwordLength, byte[]? output, uint capacity, out uint needed);

    [DllImport(LibName, CallingConvention = CallingConvention.Winapi)]
    public static extern int gzp_7z_extract(
        byte[] path, byte[]? password, uint passwordLength, long index, byte[] destDir,
        [MarshalAs(UnmanagedType.FunctionPtr)] ProgressCallbackStd? progress, IntPtr userData);

    [DllImport(LibName, CallingConvention = CallingConvention.Winapi)]
    public static extern int gzp_7z_compress(
        byte[] sourcesJson, byte[] dest, byte[]? password, uint passwordLength,
        [MarshalAs(UnmanagedType.FunctionPtr)] ProgressCallbackStd? progress, IntPtr userData);

    [DllImport(LibName, CallingConvention = CallingConvention.Winapi)]
    public static extern int gzp_7z_test(
        string path, byte[]? password, uint passwordLength,
        [MarshalAs(UnmanagedType.FunctionPtr)] ProgressCallbackStd? progress, IntPtr userData);

    // ---------- 7z 增量写入（生命周期 + 拉式条目回调） ----------

    /// <summary>条目的拉式读取回调：填充 buffer（≤capacity），返回字节数；0 = EOF；负数 = 失败。</summary>
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    public delegate int Gzp7zReadCallback(IntPtr buffer, uint capacity, IntPtr userData);

    [DllImport(LibName, CallingConvention = CallingConvention.Winapi)]
    public static extern int gzp_7z_writer_open(
        byte[] destination, byte[]? password, uint passwordLength, int encryptHeader, out IntPtr handle);

    [DllImport(LibName, CallingConvention = CallingConvention.Winapi)]
    public static extern int gzp_7z_writer_add(
        IntPtr handle, byte[] name, int isDirectory, long mtimeUnixSeconds, int hasMtime,
        [MarshalAs(UnmanagedType.FunctionPtr)] Gzp7zReadCallback? readCallback, IntPtr userData);

    [DllImport(LibName, CallingConvention = CallingConvention.Winapi)]
    public static extern int gzp_7z_writer_finish(IntPtr handle);

    [DllImport(LibName, CallingConvention = CallingConvention.Winapi)]
    public static extern int gzp_7z_writer_close(IntPtr handle);

    // ---------- 7z 条目拉式读取（无临时文件） ----------

    [DllImport(LibName, CallingConvention = CallingConvention.Winapi)]
    public static extern int gzp_7z_entry_open(
        byte[] path, byte[]? password, uint passwordLength, ulong index, out IntPtr handle);

    [DllImport(LibName, CallingConvention = CallingConvention.Winapi)]
    public static extern int gzp_7z_entry_read(
        IntPtr handle, IntPtr buffer, uint capacity, out uint read);

    [DllImport(LibName, CallingConvention = CallingConvention.Winapi)]
    public static extern int gzp_7z_entry_close(IntPtr handle);

    // ---------- RAR（核心具备 rar 能力时可用） ----------

    [DllImport(LibName, CallingConvention = CallingConvention.Winapi)]
    public static extern int gzp_rar_list_json(
        byte[] path, byte[]? password, uint passwordLength, byte[]? output, uint capacity, out uint needed);

    [DllImport(LibName, CallingConvention = CallingConvention.Winapi)]
    public static extern int gzp_rar_extract(
        byte[] path, byte[]? password, uint passwordLength, long index, byte[] destDir,
        [MarshalAs(UnmanagedType.FunctionPtr)] ProgressCallbackStd? progress, IntPtr userData);

    // ---------- 单文件编解码（bzip2 / lz4 / zstd；xz 见下方专用入口） ----------

    [DllImport(LibName, CallingConvention = CallingConvention.Winapi)]
    public static extern int gzp_codec_compress(byte[] codec, byte[] src, byte[] dst);

    [DllImport(LibName, CallingConvention = CallingConvention.Winapi)]
    public static extern int gzp_codec_decompress(byte[] codec, byte[] src, byte[] dst);

    // ---------- 流式编解码（回调推拉，零临时文件） ----------

    /// <summary>读取回调：填充 buffer（≤capacity），返回字节数；0 = EOF；负数 = 失败。</summary>
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    public delegate int GzpCodecReadCallback(IntPtr buffer, uint capacity, IntPtr userData);

    /// <summary>写入回调：消费 buffer（length 字节），0 = 成功；负数 = 失败。</summary>
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    public delegate int GzpCodecWriteCallback(IntPtr buffer, uint length, IntPtr userData);

    [DllImport(LibName, CallingConvention = CallingConvention.Winapi)]
    public static extern int gzp_codec_crun(string codec, uint level, GzpCodecReadCallback readCb, GzpCodecWriteCallback writeCb, IntPtr userData);

    [DllImport(LibName, CallingConvention = CallingConvention.Winapi)]
    public static extern int gzp_codec_drun(string codec, GzpCodecReadCallback readCb, GzpCodecWriteCallback writeCb, IntPtr userData);

    // ---------- xz ----------

    [DllImport(LibName, CallingConvention = CallingConvention.Winapi)]
    public static extern int gzp_xz_compress(byte[] src, byte[] dst);

    [DllImport(LibName, CallingConvention = CallingConvention.Winapi)]
    public static extern int gzp_xz_decompress(byte[] src, byte[] dst);

    // ---------- 工具 ----------

    /// <summary>NUL 结尾的 UTF-8 字节串（P/Invoke string 参数禁用默认 ANSI 封送，显式传 UTF-8）。</summary>
    public static byte[] Utf8Z(string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        Array.Resize(ref bytes, bytes.Length + 1); // 结尾 NUL（Rust CStr 以 0 终止）
        return bytes;
    }

    public static byte[]? PasswordBytes(string? password)
    {
        if (string.IsNullOrEmpty(password))
        {
            return null;
        }

        var bytes = Encoding.UTF8.GetBytes(password);
        Array.Resize(ref bytes, bytes.Length + 1); // 结尾 NUL 仅为安全余量（长度显式传递）
        return bytes;
    }
}
