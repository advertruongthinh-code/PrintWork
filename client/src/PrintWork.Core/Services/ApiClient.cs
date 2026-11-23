using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using PrintWork.Core.Contracts;

namespace PrintWork.Core.Services
{
    public sealed class ApiException : Exception
    {
        public ApiException(HttpStatusCode statusCode, string errorCode, string serverMessage)
            : base($"{(int)statusCode} {errorCode}: {serverMessage}")
        {
            StatusCode = statusCode;
            ErrorCode = string.IsNullOrWhiteSpace(errorCode) ? "internal_error" : errorCode;
            ServerMessage = serverMessage;
        }

        public HttpStatusCode StatusCode { get; }
        public string ErrorCode { get; }
        public string ServerMessage { get; }
    }

    public sealed class ApiClient : IDisposable
    {
        public static readonly JsonSerializerOptions JsonOptions = new()
        {
            PropertyNameCaseInsensitive = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        };

        private static readonly HttpMethod PatchMethod = new("PATCH");

        private readonly HttpClient _http;
        private readonly bool _ownsHttp;
        private readonly LocalConfigStore _configStore;
        private readonly string _clientVersion;
        private string? _bearerToken;

        static ApiClient()
        {
            // Enforce TLS 1.2 Schannel and keep parallel capacity for API + SSE on net48.
            ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12;
            if (ServicePointManager.DefaultConnectionLimit < 16)
            {
                ServicePointManager.DefaultConnectionLimit = 16;
            }
        }

        public ApiClient(LocalConfigStore configStore, string clientVersion, HttpMessageHandler? handler = null)
        {
            _configStore = configStore;
            _clientVersion = clientVersion;
            _ownsHttp = handler is null;
            _http = handler is null
                ? new HttpClient(CertificatePinValidator.CreatePinnedHandler(_configStore), disposeHandler: true)
                {
                    Timeout = TimeSpan.FromSeconds(30),
                }
                : new HttpClient(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(30) };
        }

        public event EventHandler<string>? UpgradeRequired;
        public event EventHandler<string>? SessionInvalidated;

        public string ClientVersion => _clientVersion;
        public string? BearerToken => _bearerToken;

        public void SetBearerToken(string? token)
        {
            _bearerToken = string.IsNullOrWhiteSpace(token) ? null : token!.Trim();
        }

        public void InvalidateSession(string errorCode)
        {
            _bearerToken = null;
            SessionInvalidated?.Invoke(this, errorCode);
        }

        public void Dispose()
        {
            if (_ownsHttp)
            {
                _http.Dispose();
            }
        }

        public static bool IsTransientNetworkOrGatewayError(Exception ex)
        {
            if (ex is ApiException apiEx)
            {
                return apiEx.StatusCode == HttpStatusCode.BadGateway ||
                    apiEx.StatusCode == HttpStatusCode.ServiceUnavailable ||
                    apiEx.StatusCode == HttpStatusCode.GatewayTimeout;
            }

            if (ex is OperationCanceledException oce && oce.CancellationToken.IsCancellationRequested)
            {
                return false;
            }

            bool sawNetworkOrTimeout = false;
            for (Exception? cur = ex; cur is not null; cur = cur.InnerException)
            {
                if (cur is AuthenticationException)
                {
                    return false;
                }
                if (cur is WebException webEx)
                {
                    if (webEx.Status == WebExceptionStatus.TrustFailure ||
                        webEx.Status == WebExceptionStatus.SecureChannelFailure)
                    {
                        return false;
                    }
                    sawNetworkOrTimeout = true;
                }
                else if (cur is HttpRequestException ||
                    cur is SocketException ||
                    cur is IOException ||
                    cur is TaskCanceledException ||
                    cur is TimeoutException)
                {
                    sawNetworkOrTimeout = true;
                }
            }

            return sawNetworkOrTimeout;
        }

        public Task<HealthResponse> GetHealthAsync(CancellationToken ct = default)
            => SendAsync<HealthResponse>(HttpMethod.Get, "/api/health", null, includeAuth: false, ct);

        public Task<ReleaseManifestResponse> GetVersionAsync(CancellationToken ct = default)
            => SendAsync<ReleaseManifestResponse>(HttpMethod.Get, "/api/version", null, includeAuth: false, ct);

        private const long MaxUpdateDownloadBytes = 100L * 1024 * 1024;

        public async Task DownloadUpdateToFileAsync(
            string downloadUrl,
            string destinationPath,
            IProgress<double>? progress = null,
            CancellationToken ct = default)
        {
            ClientConfig cfg = _configStore.LoadConfig();
            string path = downloadUrl.StartsWith("/", StringComparison.Ordinal) ? downloadUrl : "/" + downloadUrl;
            using var req = BuildRequest(HttpMethod.Get, cfg, path, null, includeAuth: false);
            using HttpResponseMessage resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!resp.IsSuccessStatusCode)
            {
                await ThrowMappedExceptionAsync(resp, ct);
            }

            long? totalBytes = resp.Content.Headers.ContentLength;
            if (totalBytes.HasValue && totalBytes.Value > MaxUpdateDownloadBytes)
            {
                throw new InvalidDataException("Update installer exceeds 100 MiB safety limit.");
            }
            string? dir = Path.GetDirectoryName(destinationPath);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                Directory.CreateDirectory(dir);
            }

            using Stream src = await resp.Content.ReadAsStreamAsync();
            using var dst = new FileStream(destinationPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true);
            byte[] buffer = new byte[81920];
            long copied = 0;
            int read;
            while ((read = await src.ReadAsync(buffer, 0, buffer.Length, ct)) > 0)
            {
                copied += read;
                if (copied > MaxUpdateDownloadBytes)
                {
                    throw new InvalidDataException("Update installer exceeds 100 MiB safety limit.");
                }
                await dst.WriteAsync(buffer, 0, read, ct);
                if (totalBytes.HasValue && totalBytes.Value > 0)
                {
                    progress?.Report((double)copied / totalBytes.Value);
                }
            }
            progress?.Report(1.0);
        }

        public async Task<LoginResponse> LoginAsync(string username, string password, CancellationToken ct = default)
        {
            var payload = new LoginRequest { Username = username, Password = password };
            LoginResponse resp = await SendAsync<LoginResponse>(
                HttpMethod.Post,
                "/api/auth/login",
                payload,
                includeAuth: false,
                ct);
            _bearerToken = resp.Token;
            return resp;
        }

        public async Task LogoutAsync(CancellationToken ct = default)
        {
            try
            {
                await SendNoBodyAsync(HttpMethod.Post, "/api/auth/logout", null, includeAuth: true, ct);
            }
            finally
            {
                _bearerToken = null;
            }
        }

        public Task<MeResponse> GetMeAsync(CancellationToken ct = default)
            => SendAsync<MeResponse>(HttpMethod.Get, "/api/auth/me", null, includeAuth: true, ct);

        public Task<DropzoneFilesResponse> GetDropzoneFilesAsync(CancellationToken ct = default)
            => SendAsync<DropzoneFilesResponse>(HttpMethod.Get, "/api/dropzone/files", null, includeAuth: true, ct);

        public Task<StageDropzoneFilesResponse> StageDropzoneFilesAsync(IReadOnlyList<string> relPaths, CancellationToken ct = default)
            => SendAsync<StageDropzoneFilesResponse>(
                HttpMethod.Post,
                "/api/dropzone/files",
                new StageDropzoneFilesRequest { RelPaths = new List<string>(relPaths) },
                includeAuth: true,
                ct);

        public Task<RemoveDropzoneFilesResponse> RemoveDropzoneFilesAsync(IReadOnlyList<string> relPaths, CancellationToken ct = default)
            => SendAsync<RemoveDropzoneFilesResponse>(
                HttpMethod.Post,
                "/api/dropzone/files/remove",
                new RemoveDropzoneFilesRequest { RelPaths = new List<string>(relPaths) },
                includeAuth: true,
                ct);

        public Task<OrderListResponse> ListOrdersAsync(OrderListQuery query, CancellationToken ct = default)
        {
            string url = "/api/orders" + BuildOrderQueryString(query);
            return SendAsync<OrderListResponse>(HttpMethod.Get, url, null, includeAuth: true, ct);
        }

        public Task<OrderDetailResponse> GetOrderDetailAsync(long orderId, CancellationToken ct = default)
            => SendAsync<OrderDetailResponse>(HttpMethod.Get, $"/api/orders/{orderId}", null, includeAuth: true, ct);

        public Task<BatchDraftResponse> CreateBatchDraftAsync(BatchDraftRequest request, CancellationToken ct = default)
            => SendAsync<BatchDraftResponse>(HttpMethod.Post, "/api/orders/batch-draft", request, includeAuth: true, ct);

        public Task<OrderDetailResponse> CreateManualOrderAsync(CreateManualOrderRequest request, CancellationToken ct = default)
            => SendAsync<OrderDetailResponse>(HttpMethod.Post, "/api/orders", request, includeAuth: true, ct);

        public Task<OrderDetailResponse> DuplicateOrderAsync(long orderId, CancellationToken ct = default)
            => SendAsync<OrderDetailResponse>(HttpMethod.Post, $"/api/orders/{orderId}/duplicate", null, includeAuth: true, ct);

        public Task<OrderDetailResponse> PatchOrderAsync(long orderId, OrderPatchRequest request, CancellationToken ct = default)
            => SendAsync<OrderDetailResponse>(PatchMethod, $"/api/orders/{orderId}", request, includeAuth: true, ct);

        public Task<OrderDetailResponse> PublishOrderAsync(long orderId, long expectedRevision, CancellationToken ct = default)
            => SendAsync<OrderDetailResponse>(
                HttpMethod.Post,
                $"/api/orders/{orderId}/publish",
                new PublishRequest { ExpectedRevision = expectedRevision },
                includeAuth: true,
                ct);

        public Task<OrderDetailResponse> ReplaceFileAsync(long orderId, ReplaceFileRequest request, CancellationToken ct = default)
            => SendAsync<OrderDetailResponse>(
                HttpMethod.Post,
                $"/api/orders/{orderId}/replace-file",
                request,
                includeAuth: true,
                ct);

        public Task<OrderDetailResponse> ChangePrinterAsync(long orderId, ChangePrinterRequest request, CancellationToken ct = default)
            => SendAsync<OrderDetailResponse>(
                HttpMethod.Post,
                $"/api/orders/{orderId}/change-printer",
                request,
                includeAuth: true,
                ct);

        public Task<SeenResult> MarkSeenAsync(long orderId, int expectedFileVersion, CancellationToken ct = default)
            => SendAsync<SeenResult>(
                HttpMethod.Post,
                $"/api/orders/{orderId}/seen",
                new SeenRequest { ExpectedFileVersion = expectedFileVersion },
                includeAuth: true,
                ct);

        public Task<OrderDetailResponse> CompleteOrderAsync(
            long orderId,
            long expectedRevision,
            string? reasonCode = null,
            string? reasonText = null,
            CancellationToken ct = default)
            => SendAsync<OrderDetailResponse>(
                HttpMethod.Post,
                $"/api/orders/{orderId}/complete",
                new RevisionReasonRequest
                {
                    ExpectedRevision = expectedRevision,
                    ReasonCode = reasonCode,
                    ReasonText = reasonText,
                },
                includeAuth: true,
                ct);

        public Task<OrderDetailResponse> CompleteOrderOfflineAsync(
            long orderId,
            long expectedRevision,
            string clientOpId,
            int expectedFileVersion,
            long clientCompletedAtMs,
            CancellationToken ct = default)
            => SendAsync<OrderDetailResponse>(
                HttpMethod.Post,
                $"/api/orders/{orderId}/complete",
                new RevisionReasonRequest
                {
                    ExpectedRevision = expectedRevision,
                    ClientOpId = clientOpId,
                    ExpectedFileVersion = expectedFileVersion,
                    ClientCompletedAtMs = clientCompletedAtMs,
                },
                includeAuth: true,
                ct);

        public Task<OrderDetailResponse> ReopenOrderAsync(long orderId, RevisionReasonRequest request, CancellationToken ct = default)
            => SendAsync<OrderDetailResponse>(HttpMethod.Post, $"/api/orders/{orderId}/reopen", request, includeAuth: true, ct);

        public Task<OrderDetailResponse> CancelOrderAsync(long orderId, RevisionReasonRequest request, CancellationToken ct = default)
            => SendAsync<OrderDetailResponse>(HttpMethod.Post, $"/api/orders/{orderId}/cancel", request, includeAuth: true, ct);

        public Task SoftDeleteOrderAsync(long orderId, RevisionReasonRequest request, CancellationToken ct = default)
            => SendNoBodyAsync(HttpMethod.Post, $"/api/orders/{orderId}/soft-delete", request, includeAuth: true, ct);

        public Task<MonthlyReportsView> GetMonthlyReportsAsync(string? yearMonth = null, CancellationToken ct = default)
        {
            string url = string.IsNullOrWhiteSpace(yearMonth)
                ? "/api/reports/monthly"
                : $"/api/reports/monthly?year_month={Uri.EscapeDataString(yearMonth!.Trim())}";
            return SendAsync<MonthlyReportsView>(HttpMethod.Get, url, null, includeAuth: true, ct);
        }

        public Task<MonthlyReportDetail> FinalizeMonthlyReportAsync(string yearMonth, CancellationToken ct = default)
            => SendAsync<MonthlyReportDetail>(
                HttpMethod.Post,
                $"/api/reports/monthly/{Uri.EscapeDataString(yearMonth.Trim())}/finalize",
                null,
                includeAuth: true,
                ct);

        public Task ExportMonthlyXlsxToFileAsync(
            long reportId,
            ExportXlsxRequest request,
            string destinationPath,
            CancellationToken ct = default)
            => DownloadBinaryPostAsync($"/api/reports/monthly/{reportId}/xlsx", request, destinationPath, ct);

        public Task ExportFilteredXlsxToFileAsync(
            ExportXlsxRequest request,
            string destinationPath,
            CancellationToken ct = default)
            => DownloadBinaryPostAsync("/api/exports/xlsx", request, destinationPath, ct);

        public async Task<List<PrinterRecord>> ListPrintersAsync(CancellationToken ct = default)
            => (await SendAsync<CatalogListResponse<PrinterRecord>>(HttpMethod.Get, "/api/catalogs/printers", null, includeAuth: true, ct)).Items;

        public async Task<List<SimpleCatalogRecord>> ListMaterialsAsync(CancellationToken ct = default)
            => (await SendAsync<CatalogListResponse<SimpleCatalogRecord>>(HttpMethod.Get, "/api/catalogs/materials", null, includeAuth: true, ct)).Items;

        public async Task<List<SimpleCatalogRecord>> ListPostProcessesAsync(CancellationToken ct = default)
            => (await SendAsync<CatalogListResponse<SimpleCatalogRecord>>(HttpMethod.Get, "/api/catalogs/post-processes", null, includeAuth: true, ct)).Items;

        public Task<PrinterRecord> CreatePrinterAsync(CreateCatalogPayload payload, CancellationToken ct = default)
            => SendAsync<PrinterRecord>(HttpMethod.Post, "/api/catalogs/printers", payload, includeAuth: true, ct);

        public Task<SimpleCatalogRecord> CreateSimpleCatalogAsync(string kind, CreateCatalogPayload payload, CancellationToken ct = default)
            => SendAsync<SimpleCatalogRecord>(HttpMethod.Post, $"/api/catalogs/{kind}", payload, includeAuth: true, ct);

        public Task<PrinterRecord> UpdatePrinterAsync(long id, UpdateCatalogPayload payload, CancellationToken ct = default)
            => SendAsync<PrinterRecord>(PatchMethod, $"/api/catalogs/printers/{id}", payload, includeAuth: true, ct);

        public Task<SimpleCatalogRecord> UpdateSimpleCatalogAsync(string kind, long id, UpdateCatalogPayload payload, CancellationToken ct = default)
            => SendAsync<SimpleCatalogRecord>(PatchMethod, $"/api/catalogs/{kind}/{id}", payload, includeAuth: true, ct);

        public async Task<List<long>> GetPrinterMaterialsAsync(long printerId, CancellationToken ct = default)
            => (await SendAsync<PrinterMaterialsPayload>(HttpMethod.Get, $"/api/catalogs/printers/{printerId}/materials", null, includeAuth: true, ct)).MaterialIds;

        public async Task<List<long>> PutPrinterMaterialsAsync(long printerId, List<long> materialIds, CancellationToken ct = default)
            => (await SendAsync<PrinterMaterialsPayload>(
                HttpMethod.Put,
                $"/api/catalogs/printers/{printerId}/materials",
                new PrinterMaterialsPayload { MaterialIds = materialIds },
                includeAuth: true,
                ct)).MaterialIds;

        public Task<AdminSettingsPayload> GetAdminSettingsAsync(CancellationToken ct = default)
            => SendAsync<AdminSettingsPayload>(HttpMethod.Get, "/api/admin/settings", null, includeAuth: true, ct);

        public Task<AdminSettingsPayload> PutAdminSettingsAsync(long fileRetentionDays, CancellationToken ct = default)
            => SendAsync<AdminSettingsPayload>(
                HttpMethod.Put,
                "/api/admin/settings",
                new AdminSettingsPayload { FileRetentionDays = fileRetentionDays },
                includeAuth: true,
                ct);

        public async Task<List<SessionRecord>> ListSessionsAsync(CancellationToken ct = default)
            => (await SendAsync<SessionsListResponse>(HttpMethod.Get, "/api/admin/sessions", null, includeAuth: true, ct)).Items;

        public Task RevokeSessionAsync(long sessionId, CancellationToken ct = default)
            => SendNoBodyAsync(HttpMethod.Post, $"/api/admin/sessions/{sessionId}/revoke", null, includeAuth: true, ct);

        public Task<RevokeAllResponse> RevokeAllSessionsAsync(CancellationToken ct = default)
            => SendAsync<RevokeAllResponse>(HttpMethod.Post, "/api/admin/sessions/revoke-all", null, includeAuth: true, ct);

        public HttpRequestMessage CreateAuthorizedRequest(HttpMethod method, string relativeUrl)
        {
            ClientConfig cfg = _configStore.LoadConfig();
            return BuildRequest(method, cfg, relativeUrl, null, includeAuth: true);
        }

        private async Task<T> SendAsync<T>(
            HttpMethod method,
            string relativeUrl,
            object? body,
            bool includeAuth,
            CancellationToken ct)
        {
            ClientConfig cfg = _configStore.LoadConfig();
            using HttpRequestMessage req = BuildRequest(method, cfg, relativeUrl, body, includeAuth);
            using HttpResponseMessage resp = await _http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode)
            {
                await ThrowMappedExceptionAsync(resp, ct);
            }

            string json = await resp.Content.ReadAsStringAsync();
            T? parsed = JsonSerializer.Deserialize<T>(json, JsonOptions);
            if (parsed is null)
            {
                throw new ApiException(resp.StatusCode, "internal_error", "empty JSON response");
            }
            return parsed;
        }

        private async Task SendNoBodyAsync(
            HttpMethod method,
            string relativeUrl,
            object? body,
            bool includeAuth,
            CancellationToken ct)
        {
            ClientConfig cfg = _configStore.LoadConfig();
            using HttpRequestMessage req = BuildRequest(method, cfg, relativeUrl, body, includeAuth);
            using HttpResponseMessage resp = await _http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode)
            {
                await ThrowMappedExceptionAsync(resp, ct);
            }
        }

        private async Task DownloadBinaryPostAsync(
            string relativeUrl,
            ExportXlsxRequest body,
            string destinationPath,
            CancellationToken ct)
        {
            ClientConfig cfg = _configStore.LoadConfig();
            using HttpRequestMessage req = BuildRequest(HttpMethod.Post, cfg, relativeUrl, body, includeAuth: true);
            using HttpResponseMessage resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!resp.IsSuccessStatusCode)
            {
                await ThrowMappedExceptionAsync(resp, ct);
            }

            string? dir = Path.GetDirectoryName(destinationPath);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                Directory.CreateDirectory(dir);
            }

            using Stream src = await resp.Content.ReadAsStreamAsync();
            using var dst = new FileStream(destinationPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true);
            await src.CopyToAsync(dst, 81920, ct);
        }

        private HttpRequestMessage BuildRequest(
            HttpMethod method,
            ClientConfig cfg,
            string relativeUrl,
            object? body,
            bool includeAuth)
        {
            string fullUrl = cfg.ServerBaseUrl.TrimEnd('/') + relativeUrl;
            var req = new HttpRequestMessage(method, fullUrl);

            req.Headers.TryAddWithoutValidation("X-PrintWork-Client-Version", _clientVersion);
            if (!string.IsNullOrWhiteSpace(cfg.DeviceId))
            {
                req.Headers.TryAddWithoutValidation("X-PrintWork-Device-Id", cfg.DeviceId.Trim());
            }
            if (includeAuth && !string.IsNullOrWhiteSpace(_bearerToken))
            {
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _bearerToken);
            }

            if (body is not null)
            {
                string json = JsonSerializer.Serialize(body, JsonOptions);
                req.Content = new StringContent(json, Encoding.UTF8, "application/json");
            }

            return req;
        }

        private async Task ThrowMappedExceptionAsync(HttpResponseMessage resp, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            string raw = await resp.Content.ReadAsStringAsync();
            string code = (int)resp.StatusCode == 426 ? "client_upgrade_required" : "internal_error";
            string msg = raw;

            try
            {
                ApiErrorResponse? parsed = JsonSerializer.Deserialize<ApiErrorResponse>(raw, JsonOptions);
                if (parsed is not null && !string.IsNullOrWhiteSpace(parsed.ErrorCode))
                {
                    code = parsed.ErrorCode;
                    msg = string.IsNullOrWhiteSpace(parsed.Message) ? code : parsed.Message;
                }
            }
            catch
            {
                // Keep HTTP status fallback when response is not JSON.
            }

            if ((int)resp.StatusCode == 426 || string.Equals(code, "client_upgrade_required", StringComparison.Ordinal))
            {
                UpgradeRequired?.Invoke(this, msg);
            }
            else if (resp.StatusCode == HttpStatusCode.Unauthorized &&
                (string.Equals(code, "session_expired", StringComparison.Ordinal) ||
                 string.Equals(code, "session_revoked", StringComparison.Ordinal)))
            {
                _bearerToken = null;
                SessionInvalidated?.Invoke(this, code);
            }

            throw new ApiException(resp.StatusCode, code, msg);
        }

        private static string BuildOrderQueryString(OrderListQuery q)
        {
            var pairs = new List<string>();
            if (q.Limit.HasValue)
            {
                pairs.Add("limit=" + q.Limit.Value.ToString(CultureInfo.InvariantCulture));
            }
            if (!string.IsNullOrWhiteSpace(q.Cursor))
            {
                pairs.Add("cursor=" + Uri.EscapeDataString(q.Cursor!.Trim()));
            }
            if (!string.IsNullOrWhiteSpace(q.Scope))
            {
                pairs.Add("scope=" + Uri.EscapeDataString(q.Scope!.Trim()));
            }
            if (!string.IsNullOrWhiteSpace(q.Month))
            {
                pairs.Add("month=" + Uri.EscapeDataString(q.Month!.Trim()));
            }
            if (!string.IsNullOrWhiteSpace(q.Status))
            {
                pairs.Add("status=" + Uri.EscapeDataString(q.Status!.Trim()));
            }
            if (q.PrinterId.HasValue)
            {
                pairs.Add("printer_id=" + q.PrinterId.Value.ToString(CultureInfo.InvariantCulture));
            }
            if (!string.IsNullOrWhiteSpace(q.Assignee))
            {
                pairs.Add("assignee=" + Uri.EscapeDataString(q.Assignee!.Trim()));
            }
            if (!string.IsNullOrWhiteSpace(q.Performer))
            {
                pairs.Add("performer=" + Uri.EscapeDataString(q.Performer!.Trim()));
            }
            if (!string.IsNullOrWhiteSpace(q.Q))
            {
                pairs.Add("q=" + Uri.EscapeDataString(q.Q!.Trim()));
            }

            return pairs.Count == 0 ? string.Empty : "?" + string.Join("&", pairs);
        }
    }
}
