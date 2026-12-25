using System;
using System.Diagnostics;

namespace Workbench.Links
{
    public static class LinkValidation
    {
        public static bool TryNormalizeUrl(string rawUrl, out string normalized, out string error)
        {
            normalized = string.Empty;
            error = string.Empty;

            if (string.IsNullOrWhiteSpace(rawUrl))
            {
                error = "请填写网址链接。";
                return false;
            }

            string trimmed = rawUrl.Trim();
            foreach (char ch in trimmed)
            {
                if (char.IsWhiteSpace(ch) || char.IsControl(ch))
                {
                    error = "网址不能包含空格或控制字符。";
                    return false;
                }
            }

            string candidate = trimmed;
            if (trimmed.IndexOf("://", StringComparison.Ordinal) < 0)
            {
                if (trimmed.StartsWith("\\\\", StringComparison.Ordinal) ||
                    trimmed.StartsWith("//", StringComparison.Ordinal) ||
                    (trimmed.Length >= 2 && char.IsLetter(trimmed[0]) && trimmed[1] == ':'))
                {
                    error = "仅支持 http:// 或 https:// 网址链接。";
                    return false;
                }

                int slashIdx = trimmed.IndexOfAny(new[] { '/', '?', '#' });
                string authority = slashIdx >= 0 ? trimmed.Substring(0, slashIdx) : trimmed;
                int colonIdx = authority.IndexOf(':');
                if (colonIdx >= 0)
                {
                    string portText = authority.Substring(colonIdx + 1);
                    int port;
                    if (colonIdx == 0 || !int.TryParse(portText, out port) || port < 1 || port > 65535)
                    {
                        error = "仅支持 http:// 或 https:// 网址链接。";
                        return false;
                    }
                }

                candidate = "https://" + trimmed;
            }

            Uri uri;
            if (!Uri.TryCreate(candidate, UriKind.Absolute, out uri))
            {
                error = "网址格式无效，请检查后重试。";
                return false;
            }

            bool isHttp = string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase);
            bool isHttps = string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);
            if ((!isHttp && !isHttps) || string.IsNullOrWhiteSpace(uri.Host))
            {
                error = "仅支持 http:// 或 https:// 网址链接。";
                return false;
            }

            normalized = uri.AbsoluteUri;
            return true;
        }

        public static void OpenInDefaultBrowser(string url)
        {
            string normalized;
            string error;
            if (!TryNormalizeUrl(url, out normalized, out error))
            {
                throw new ArgumentException(error, "url");
            }

            ProcessStartInfo psi = new ProcessStartInfo(normalized);
            psi.UseShellExecute = true;
            Process proc = Process.Start(psi);
            if (proc != null)
            {
                proc.Dispose();
            }
        }
    }
}
