using System;
using System.IO;
using System.Text.Json;

namespace KeeprawMail.Services
{
    /// <summary>
    /// 解析 Google / Microsoft OAuth 客户端配置。
    ///
    /// Client ID 绝不写入源码。按以下优先级解析：
    ///   1. 环境变量 KEEPRAWMAIL_GOOGLE_CLIENT_ID / KEEPRAWMAIL_GOOGLE_CLIENT_SECRET、
    ///      KEEPRAWMAIL_MICROSOFT_CLIENT_ID / KEEPRAWMAIL_MICROSOFT_CLIENT_SECRET
    ///   2. 当前数据目录下的 oauth.credentials.json
    ///
    /// 两种方式都不会把凭据写入版本库。
    /// </summary>
    public static class OAuthCredentials
    {
        private const string GoogleClientIdVariable = "KEEPRAWMAIL_GOOGLE_CLIENT_ID";
        private const string GoogleClientSecretVariable = "KEEPRAWMAIL_GOOGLE_CLIENT_SECRET";
        private const string MicrosoftClientIdVariable = "KEEPRAWMAIL_MICROSOFT_CLIENT_ID";
        private const string MicrosoftClientSecretVariable = "KEEPRAWMAIL_MICROSOFT_CLIENT_SECRET";

        private static string MissingGoogleClientIdMessage =>
            "未配置 Google OAuth Client ID。请设置环境变量 " + GoogleClientIdVariable +
            "，或创建文件 " + GetCredentialsFilePath() +
            "（内容为 {\"clientId\":\"...\",\"clientSecret\":\"...\"}）。" +
            "获取方式见 docs/HowToGetGmailClientId.md。";

        private static string MissingMicrosoftClientIdMessage =>
            "未配置 Microsoft OAuth Client ID。请设置环境变量 " + MicrosoftClientIdVariable +
            "，或在文件 " + GetCredentialsFilePath() +
            " 中加入 \"microsoftClientId\":\"...\"。获取方式见 docs/HowToGetMicrosoftClientId.md。";

        private static readonly Lazy<string> LazyGoogleClientId = new(() => Read(Environment.GetEnvironmentVariable(GoogleClientIdVariable), "clientId") ?? "");
        private static readonly Lazy<string> LazyGoogleClientSecret = new(() => Read(Environment.GetEnvironmentVariable(GoogleClientSecretVariable), "clientSecret") ?? "");
        private static readonly Lazy<string> LazyMicrosoftClientId = new(() => Read(Environment.GetEnvironmentVariable(MicrosoftClientIdVariable), "microsoftClientId") ?? "");
        private static readonly Lazy<string> LazyMicrosoftClientSecret = new(() => Read(Environment.GetEnvironmentVariable(MicrosoftClientSecretVariable), "microsoftClientSecret") ?? "");

        /// <summary>Google OAuth 客户端 ID。</summary>
        public static string ClientId => LazyGoogleClientId.Value;
        /// <summary>Google OAuth 客户端密钥。桌面应用通常可以留空。</summary>
        public static string ClientSecret => LazyGoogleClientSecret.Value;
        public static bool IsConfigured => ClientId.Length > 0;

        /// <summary>Microsoft OAuth 客户端 ID。</summary>
        public static string MicrosoftClientId => LazyMicrosoftClientId.Value;
        /// <summary>Microsoft 公共桌面客户端通常不使用密钥；留空表示不发送该参数。</summary>
        public static string MicrosoftClientSecret => LazyMicrosoftClientSecret.Value;
        public static bool IsMicrosoftConfigured => MicrosoftClientId.Length > 0;

        /// <summary>先取环境变量，取不到再回退到本地凭据文件。</summary>
        private static string? Read(string? fromEnvironment, string jsonKey)
        {
            if (!string.IsNullOrWhiteSpace(fromEnvironment))
                return fromEnvironment.Trim();

            try
            {
                var path = GetCredentialsFilePath();
                if (!File.Exists(path))
                    return null;

                using var doc = JsonDocument.Parse(File.ReadAllText(path));
                if (doc.RootElement.ValueKind != JsonValueKind.Object)
                    return null;

                return doc.RootElement.TryGetProperty(jsonKey, out var value)
                    ? value.GetString()
                    : null;
            }
            catch (JsonException ex)
            {
                throw new InvalidOperationException($"OAuth 凭据文件不是有效的 JSON：{GetCredentialsFilePath()}（{ex.Message}）", ex);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new InvalidOperationException($"无法读取 OAuth 凭据文件：{GetCredentialsFilePath()}（{ex.Message}）", ex);
            }
        }

        private static string GetCredentialsFilePath() => Path.Combine(Data.AppPaths.Root, "oauth.credentials.json");

        /// <summary>确保 Google 凭据已配置，未配置时抛出带操作指引的异常。</summary>
        public static void EnsureConfigured()
        {
            if (!IsConfigured)
                throw new InvalidOperationException(MissingGoogleClientIdMessage);
        }

        /// <summary>确保 Microsoft 凭据已配置，未配置时抛出带操作指引的异常。</summary>
        public static void EnsureMicrosoftConfigured()
        {
            if (!IsMicrosoftConfigured)
                throw new InvalidOperationException(MissingMicrosoftClientIdMessage);
        }
    }
}
