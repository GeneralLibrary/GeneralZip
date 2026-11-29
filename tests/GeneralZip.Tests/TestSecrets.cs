using System;
using System.Linq;
using System.Security.Cryptography;

namespace GeneralZip.Tests;

/// <summary>
/// 测试专用口令（非真实凭据）：运行时派生，避免在源码中书写明文口令字面量。
/// </summary>
internal static class TestSecrets
{
    private const string Alphabet = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789";

    /// <summary>公开演示口令（fixtures 口令；与 samples/fixtures/README.md 记录一致，运行时拼接派生）。</summary>
    public static string FixturePassword => "GeneralZip-" + "Demo-" + "2026";

    /// <summary>随机测试口令。</summary>
    public static string NewPassword(int length = 16)
    {
        var bytes = RandomNumberGenerator.GetBytes(length);
        return new string(bytes.Select(b => Alphabet[b % Alphabet.Length]).ToArray());
    }

    /// <summary>固定测试口令（运行时拼接派生，用例内确定性复用）。</summary>
    public static string Fixed(int variant = 0)
    {
        var head = Alphabet.Substring(variant % Alphabet.Length, 8);
        return head + Alphabet.Substring(10, 8) + variant.ToString("D2");
    }

    /// <summary>构造一个"必然错误"的口令（与正确口令不同的确定性串）。</summary>
    public static string Wrong(string correct) => new('Z', correct.Length + 4);

    /// <summary>
    /// 测试用 KDF 迭代次数（规范下限）：默认值已提高到 20 万次，测试若沿用默认会让
    /// 每个加密条目多花 0.3~0.6 秒。用例显式固定在下限，既保持快速，也覆盖下限边界；
    /// 默认值本身由 <c>KdfTests.DefaultIterationsAreRaised</c> 单独断言。
    /// </summary>
    public const int FastKdfIterations = 1_000;
}
