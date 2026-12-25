using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Threading.Tasks;
using PrintWork.Core.Contracts;

namespace PrintWork.Core.Services
{
    /// <summary>Maps API and network exceptions to localized text; shared by the WPF view models and the Web bridge.</summary>
    public static class ErrorTranslator
    {
        /// <summary>What a queue file may keep of a failure: a code, never the text of a server or gateway.</summary>
        public static string StoredCode(Exception ex) => ex is ApiException { HasServerCode: true } api ? api.ErrorCode : "server_unreachable";

        /// <summary>Text for a stored code; a sentence written by an older version is shown as it is.</summary>
        public static string TranslateStored(string? stored, ILocalizationProvider loc) =>
            string.IsNullOrEmpty(stored) ? string.Empty :
            stored!.All(c => c is (>= 'a' and <= 'z') or '_') ? loc.Get(LocalizationKeys.ErrorKey(stored!)) : stored!;

        public static string Translate(Exception ex, ILocalizationProvider loc, string? serverUrl = null)
        {
            if (ex is ApiException apiEx)
            {
                if ((apiEx.StatusCode == HttpStatusCode.BadGateway ||
                     apiEx.StatusCode == HttpStatusCode.ServiceUnavailable) &&
                    string.Equals(apiEx.ErrorCode, "internal_error", StringComparison.Ordinal))
                {
                    string host = string.IsNullOrWhiteSpace(serverUrl) ? "-" : serverUrl!.Trim();
                    return loc.Format(LocalizationKeys.NetUnreachable, host);
                }
                if (apiEx.StatusCode == HttpStatusCode.GatewayTimeout &&
                    string.Equals(apiEx.ErrorCode, "internal_error", StringComparison.Ordinal))
                {
                    string host = string.IsNullOrWhiteSpace(serverUrl) ? "-" : serverUrl!.Trim();
                    return loc.Format(LocalizationKeys.NetTimeout, host);
                }
                if (ApiClient.IsNetworkZoneForbidden(apiEx))
                {
                    return loc.Get(LocalizationKeys.ErrorNetworkZoneForbiddenLogin);
                }
                string localized = loc.Get(LocalizationKeys.ErrorKey(apiEx.ErrorCode));
                return string.IsNullOrWhiteSpace(localized) ? apiEx.ServerMessage : localized;
            }

            if (ex is DuplicatePendingUnreadableException)
            {
                return loc.Get(LocalizationKeys.ErrorDuplicatePendingUnreadable);
            }

            if (ex is DuplicateInProgressException)
            {
                return loc.Get(LocalizationKeys.ErrorDuplicateInProgress);
            }

            WebException? webEx = null;
            SocketException? socketEx = null;
            AuthenticationException? authEx = null;
            bool isTimeout = false;
            Exception innermost = ex;

            for (Exception? cur = ex; cur is not null; cur = cur.InnerException)
            {
                innermost = cur;
                if (cur is WebException w && webEx is null)
                {
                    webEx = w;
                }
                if (cur is SocketException s && socketEx is null)
                {
                    socketEx = s;
                }
                if (cur is AuthenticationException a && authEx is null)
                {
                    authEx = a;
                }
                if (cur is TaskCanceledException || cur is TimeoutException)
                {
                    isTimeout = true;
                }
            }

            string target = string.IsNullOrWhiteSpace(serverUrl) ? "-" : serverUrl!.Trim();
            if (isTimeout || webEx?.Status == WebExceptionStatus.Timeout)
            {
                return loc.Format(LocalizationKeys.NetTimeout, target);
            }
            if (authEx is not null ||
                webEx?.Status == WebExceptionStatus.TrustFailure ||
                webEx?.Status == WebExceptionStatus.SecureChannelFailure)
            {
                return loc.Format(LocalizationKeys.NetTlsFailed, target);
            }
            if (webEx?.Status == WebExceptionStatus.NameResolutionFailure ||
                socketEx?.SocketErrorCode == SocketError.HostNotFound)
            {
                return loc.Format(LocalizationKeys.NetDnsFailed, target);
            }
            if (webEx?.Status == WebExceptionStatus.ConnectFailure ||
                webEx?.Status == WebExceptionStatus.ConnectionClosed ||
                webEx?.Status == WebExceptionStatus.ReceiveFailure ||
                webEx?.Status == WebExceptionStatus.SendFailure ||
                socketEx is not null)
            {
                return loc.Format(LocalizationKeys.NetUnreachable, target);
            }
            if (ex is HttpRequestException)
            {
                string detail = string.IsNullOrWhiteSpace(innermost.Message) ? ex.Message : innermost.Message;
                return loc.Format(LocalizationKeys.NetGeneric, target, detail);
            }

            return ex.Message;
        }
    }
}
