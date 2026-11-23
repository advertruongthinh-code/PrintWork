using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using PrintWork.Core.Contracts;

namespace PrintWork.Core.Tests
{
    internal sealed class RecordedRequest
    {
        public HttpMethod Method { get; set; } = HttpMethod.Get;
        public string PathAndQuery { get; set; } = string.Empty;
        public string Body { get; set; } = string.Empty;
        public string? DeviceIdHeader { get; set; }
        public string? ClientVersionHeader { get; set; }
    }

    internal sealed class StubHttpHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, string, HttpResponseMessage> _responder;
        private readonly object _lock = new();

        public StubHttpHandler(Func<HttpRequestMessage, string, HttpResponseMessage> responder)
        {
            _responder = responder;
        }

        public List<RecordedRequest> Requests { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string body = request.Content is null
                ? string.Empty
                : await request.Content.ReadAsStringAsync();

            request.Headers.TryGetValues("X-PrintWork-Device-Id", out IEnumerable<string>? didVals);
            request.Headers.TryGetValues("X-PrintWork-Client-Version", out IEnumerable<string>? cvVals);

            lock (_lock)
            {
                Requests.Add(new RecordedRequest
                {
                    Method = request.Method,
                    PathAndQuery = request.RequestUri?.PathAndQuery ?? string.Empty,
                    Body = body,
                    DeviceIdHeader = didVals is null ? null : string.Join(",", didVals),
                    ClientVersionHeader = cvVals is null ? null : string.Join(",", cvVals),
                });
            }

            return _responder(request, body);
        }

        public static HttpResponseMessage JsonResponse(HttpStatusCode code, string json)
        {
            return new HttpResponseMessage(code)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
            };
        }
    }

    internal sealed class TestLocalizationProvider : ILocalizationProvider
    {
        public string Get(string key) => $"loc:{key}";
        public string Format(string key, params object[] args) => $"loc:{key}:" + string.Join("|", args);
    }

    internal sealed class TempDirScope : IDisposable
    {
        public TempDirScope()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "pw-test-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(Path))
                {
                    Directory.Delete(Path, recursive: true);
                }
            }
            catch
            {
                // Ignore cleanup error in temp directory.
            }
        }
    }
}
