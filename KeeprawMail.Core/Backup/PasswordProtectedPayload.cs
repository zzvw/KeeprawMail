using System.Security.Cryptography;
using System.Text.Json.Nodes;

namespace KeeprawMail.Core.Backup;

/// <summary>
/// 备份凭据的密码加密格式。明文只在内存中出现；ZIP 中保存盐、随机 nonce、密文和认证标签。
/// 算法与参数显式写入 JSON，未来更换格式时能识别，不用反射序列化。
/// </summary>
public static class PasswordProtectedPayload
{
    public const int Iterations = 210_000;
    private const int KeyBytes = 32;
    private const int SaltBytes = 16;
    private const int NonceBytes = 12;
    private const int TagBytes = 16;

    public static string Protect(byte[] plaintext, string password)
    {
        if (string.IsNullOrEmpty(password)) throw new ArgumentException("备份密码不能为空。", nameof(password));
        var salt = RandomNumberGenerator.GetBytes(SaltBytes);
        var nonce = RandomNumberGenerator.GetBytes(NonceBytes);
        var key = Rfc2898DeriveBytes.Pbkdf2(password, salt, Iterations, HashAlgorithmName.SHA256, KeyBytes);
        try
        {
            var cipher = new byte[plaintext.Length];
            var tag = new byte[TagBytes];
            using (var aes = new AesGcm(key, TagBytes))
                aes.Encrypt(nonce, plaintext, cipher, tag);
            var packed = new byte[cipher.Length + tag.Length];
            cipher.CopyTo(packed, 0);
            tag.CopyTo(packed, cipher.Length);
            var json = new JsonObject
            {
                ["alg"] = "AES-256-GCM",
                ["kdf"] = "PBKDF2-SHA256",
                ["iterations"] = Iterations,
                ["salt"] = Convert.ToBase64String(salt),
                ["nonce"] = Convert.ToBase64String(nonce),
                ["payload"] = Convert.ToBase64String(packed),
            };
            return json.ToJsonString();
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    /// <summary>解密。密码错误或认证标签不匹配时抛 <see cref="CryptographicException"/>，调用方转成用户可读错误。</summary>
    public static byte[] Unprotect(string json, string password)
    {
        if (string.IsNullOrEmpty(password)) throw new ArgumentException("请输入备份密码。", nameof(password));
        JsonObject obj;
        try
        {
            obj = JsonNode.Parse(json) as JsonObject ?? throw new CryptographicException("加密凭据格式无效。");
        }
        catch (System.Text.Json.JsonException ex)
        {
            throw new CryptographicException("加密凭据格式无效。", ex);
        }
        if ((string?)obj["alg"] != "AES-256-GCM" || (string?)obj["kdf"] != "PBKDF2-SHA256")
            throw new CryptographicException("不支持的加密凭据格式。");
        var iterations = (int?)obj["iterations"] ?? throw new CryptographicException("加密凭据缺少迭代次数。");
        if (iterations < 100_000 || iterations > 2_000_000) throw new CryptographicException("加密凭据参数无效。");
        byte[] salt, nonce, packed;
        try
        {
            salt = Convert.FromBase64String((string?)obj["salt"] ?? throw new CryptographicException("加密凭据缺少盐。"));
            nonce = Convert.FromBase64String((string?)obj["nonce"] ?? throw new CryptographicException("加密凭据缺少 nonce。"));
            packed = Convert.FromBase64String((string?)obj["payload"] ?? throw new CryptographicException("加密凭据缺少密文。"));
        }
        catch (FormatException ex)
        {
            throw new CryptographicException("加密凭据格式无效。", ex);
        }
        if (salt.Length != SaltBytes || nonce.Length != NonceBytes || packed.Length < TagBytes)
            throw new CryptographicException("加密凭据长度无效。");

        var key = Rfc2898DeriveBytes.Pbkdf2(password, salt, iterations, HashAlgorithmName.SHA256, KeyBytes);
        try
        {
            var cipherLength = packed.Length - TagBytes;
            var plain = new byte[cipherLength];
            using (var aes = new AesGcm(key, TagBytes))
                aes.Decrypt(nonce, packed.AsSpan(0, cipherLength), packed.AsSpan(cipherLength, TagBytes), plain);
            return plain;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }
}
