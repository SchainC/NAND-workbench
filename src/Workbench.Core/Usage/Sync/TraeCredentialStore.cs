using System;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Workbench.Core.Contracts;
using Workbench.Core.Infrastructure;

namespace Workbench.Core.Usage.Sync
{
    public sealed class TraeCredentialStore : ITraeCredentialStore
    {
        public const string DefaultBaseUrl = "https://console.enterprise.trae.cn";

        private const uint CryptProtectUiForbidden = 0x01;
        private static readonly byte[] DpapiEntropy = Encoding.UTF8.GetBytes("PersonalWorkbench:TraeCredentials:v1");
        private static readonly UTF8Encoding StrictUtf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

        private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            WriteIndented = true
        };

        [StructLayout(LayoutKind.Sequential)]
        private struct DataBlob
        {
            public int cbData;
            public IntPtr pbData;
        }

        [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CryptProtectData(
            ref DataBlob pDataIn,
            string? szDataDescr,
            ref DataBlob pOptionalEntropy,
            IntPtr pvReserved,
            IntPtr pPromptStruct,
            uint dwFlags,
            out DataBlob pDataOut);

        [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CryptUnprotectData(
            ref DataBlob pDataIn,
            IntPtr ppszDataDescr,
            ref DataBlob pOptionalEntropy,
            IntPtr pvReserved,
            IntPtr pPromptStruct,
            uint dwFlags,
            out DataBlob pDataOut);

        [DllImport("kernel32.dll")]
        private static extern IntPtr LocalFree(IntPtr hMem);

        private sealed class StoredCredentialPayload
        {
            public string? baseUrl { get; set; }
            public string? email { get; set; }
            public string? protectedPassword { get; set; }
            public string? updatedUtc { get; set; }
        }

        public string GetCredentialPath(string dbPath)
        {
            if (string.IsNullOrWhiteSpace(dbPath))
            {
                throw new ArgumentException("DbPath is required.", nameof(dbPath));
            }

            string dir = Path.GetDirectoryName(Path.GetFullPath(dbPath))
                ?? throw new ArgumentException("DbPath must include a directory.", nameof(dbPath));
            return Path.Combine(dir, "trae-credentials.json");
        }

        public string ResolveBaseUrl(string? baseUrl)
        {
            string value = string.IsNullOrWhiteSpace(baseUrl)
                ? DefaultBaseUrl
                : baseUrl.Trim().TrimEnd('/');

            if (!Uri.TryCreate(value, UriKind.Absolute, out Uri? uri) ||
                !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
                string.IsNullOrEmpty(uri.Host))
            {
                throw new ArgumentException("TRAE 服务地址必须为有效的 HTTPS 网址。", nameof(baseUrl));
            }

            return value;
        }

        public void SaveCredentials(string dbPath, string email, string password, string? baseUrl = null)
        {
            string cleanEmail = email?.Trim() ?? string.Empty;
            if (cleanEmail.Length == 0)
            {
                throw new ArgumentException("请输入 TRAE 登录邮箱。", nameof(email));
            }

            if (string.IsNullOrEmpty(password))
            {
                throw new ArgumentException("请输入 TRAE 登录密码。", nameof(password));
            }

            string cleanBase = ResolveBaseUrl(baseUrl);
            string path = GetCredentialPath(dbPath);
            var payload = new StoredCredentialPayload
            {
                baseUrl = cleanBase,
                email = cleanEmail,
                protectedPassword = ProtectSecret(password),
                updatedUtc = DateTimeOffset.UtcNow.ToString("o", CultureInfo.InvariantCulture)
            };

            string json = JsonSerializer.Serialize(payload, JsonOptions);
            AtomicJsonWriter.WriteAtomic(path, json);
        }

        public TraeCredentials? LoadCredentials(string dbPath)
        {
            string path = GetCredentialPath(dbPath);
            if (!File.Exists(path))
            {
                return null;
            }

            StoredCredentialPayload? raw = ReadPayload(path);
            if (raw == null || string.IsNullOrWhiteSpace(raw.email) || string.IsNullOrEmpty(raw.protectedPassword))
            {
                return null;
            }

            string password;
            try
            {
                password = UnprotectSecret(raw.protectedPassword);
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException(
                    "本机保存的 TRAE 凭据无法解密（可能更换了 Windows 用户），请重新输入账号密码。",
                    ex);
            }

            if (string.IsNullOrEmpty(password))
            {
                return null;
            }

            return new TraeCredentials
            {
                BaseUrl = ResolveBaseUrl(raw.baseUrl),
                Email = raw.email.Trim(),
                Password = password,
                UpdatedUtc = raw.updatedUtc ?? string.Empty
            };
        }

        public TraeCredentialSummary? GetCredentialSummary(string dbPath)
        {
            string path = GetCredentialPath(dbPath);
            if (!File.Exists(path))
            {
                return null;
            }

            try
            {
                StoredCredentialPayload? raw = ReadPayload(path);
                if (raw == null || string.IsNullOrWhiteSpace(raw.email) || string.IsNullOrEmpty(raw.protectedPassword))
                {
                    return null;
                }

                return new TraeCredentialSummary
                {
                    BaseUrl = string.IsNullOrWhiteSpace(raw.baseUrl) ? DefaultBaseUrl : raw.baseUrl,
                    Email = raw.email.Trim(),
                    UpdatedUtc = raw.updatedUtc ?? string.Empty
                };
            }
            catch
            {
                return null;
            }
        }

        public bool HasCredentials(string dbPath)
        {
            return GetCredentialSummary(dbPath) != null;
        }

        public void RemoveCredentials(string dbPath)
        {
            string path = GetCredentialPath(dbPath);
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }

        private static StoredCredentialPayload? ReadPayload(string path)
        {
            string json = File.ReadAllText(path, StrictUtf8);
            if (string.IsNullOrWhiteSpace(json))
            {
                return null;
            }

            return JsonSerializer.Deserialize<StoredCredentialPayload>(json, JsonOptions);
        }

        private static string ProtectSecret(string plainText)
        {
            if (string.IsNullOrEmpty(plainText))
            {
                return string.Empty;
            }

            byte[] plainBytes = StrictUtf8.GetBytes(plainText);
            DataBlob inBlob = default;
            DataBlob entropyBlob = default;
            DataBlob outBlob = default;
            try
            {
                inBlob = AllocateBlob(plainBytes);
                entropyBlob = AllocateBlob(DpapiEntropy);
                if (!CryptProtectData(
                    ref inBlob,
                    szDataDescr: null,
                    ref entropyBlob,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    CryptProtectUiForbidden,
                    out outBlob))
                {
                    int err = Marshal.GetLastWin32Error();
                    throw new CryptographicException($"DPAPI CryptProtectData failed (Win32 error {err}).");
                }

                byte[] protectedBytes = CopyBlob(outBlob);
                return Convert.ToBase64String(protectedBytes);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plainBytes);
                FreeInputBlob(ref inBlob, clearBeforeFree: true);
                FreeInputBlob(ref entropyBlob, clearBeforeFree: false);
                FreeOutputBlob(ref outBlob);
            }
        }

        private static string UnprotectSecret(string protectedBase64)
        {
            if (string.IsNullOrEmpty(protectedBase64))
            {
                return string.Empty;
            }

            byte[] protectedBytes = Convert.FromBase64String(protectedBase64);
            byte[]? plainBytes = null;
            DataBlob inBlob = default;
            DataBlob entropyBlob = default;
            DataBlob outBlob = default;
            try
            {
                inBlob = AllocateBlob(protectedBytes);
                entropyBlob = AllocateBlob(DpapiEntropy);
                if (!CryptUnprotectData(
                    ref inBlob,
                    IntPtr.Zero,
                    ref entropyBlob,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    CryptProtectUiForbidden,
                    out outBlob))
                {
                    int err = Marshal.GetLastWin32Error();
                    throw new CryptographicException($"DPAPI CryptUnprotectData failed (Win32 error {err}).");
                }

                plainBytes = CopyBlob(outBlob);
                return StrictUtf8.GetString(plainBytes);
            }
            finally
            {
                if (plainBytes != null)
                {
                    CryptographicOperations.ZeroMemory(plainBytes);
                }

                FreeInputBlob(ref inBlob, clearBeforeFree: false);
                FreeInputBlob(ref entropyBlob, clearBeforeFree: false);
                FreeOutputBlob(ref outBlob, clearBeforeFree: true);
            }
        }

        private static DataBlob AllocateBlob(byte[] bytes)
        {
            IntPtr ptr = Marshal.AllocHGlobal(bytes.Length);
            Marshal.Copy(bytes, 0, ptr, bytes.Length);
            return new DataBlob
            {
                cbData = bytes.Length,
                pbData = ptr
            };
        }

        private static byte[] CopyBlob(DataBlob blob)
        {
            if (blob.pbData == IntPtr.Zero || blob.cbData <= 0)
            {
                return Array.Empty<byte>();
            }

            byte[] bytes = new byte[blob.cbData];
            Marshal.Copy(blob.pbData, bytes, 0, blob.cbData);
            return bytes;
        }

        private static void FreeInputBlob(ref DataBlob blob, bool clearBeforeFree)
        {
            if (blob.pbData == IntPtr.Zero)
            {
                return;
            }

            if (clearBeforeFree && blob.cbData > 0)
            {
                byte[] zeros = new byte[blob.cbData];
                Marshal.Copy(zeros, 0, blob.pbData, blob.cbData);
            }

            Marshal.FreeHGlobal(blob.pbData);
            blob.pbData = IntPtr.Zero;
            blob.cbData = 0;
        }

        private static void FreeOutputBlob(ref DataBlob blob, bool clearBeforeFree = false)
        {
            if (blob.pbData == IntPtr.Zero)
            {
                return;
            }

            if (clearBeforeFree && blob.cbData > 0)
            {
                byte[] zeros = new byte[blob.cbData];
                Marshal.Copy(zeros, 0, blob.pbData, blob.cbData);
            }

            LocalFree(blob.pbData);
            blob.pbData = IntPtr.Zero;
            blob.cbData = 0;
        }
    }
}
