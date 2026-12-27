using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using PrintWork.Core.Contracts;
using PrintWork.Core.Services;
using PrintWork.Desktop.Services;
using Xunit;

namespace PrintWork.Core.Tests
{
    /// <summary>What a page hears that is still loading, or is between two streams, when the server says something: real host, real bridge.</summary>
    public sealed class LoadingPageEventsTests : IDisposable
    {
        private const string End = "qa.end";
        private readonly BridgeFixture _f = new();
        private readonly LocalWebHost _host;
        private readonly HttpClient _http;
        private readonly string _window;

        public LoadingPageEventsTests()
        {
            _f.SignIn("coord-1");
            var backend = new CoreBridgeBackend(_f.Api, _f.Store, new UpdateService(_f.Api, _f.Store), () => null, () => { }, office: _f.Bridge);
            _host = PrintWork.Desktop.App.CreateWebHost(backend, () => false, new StartupOptions());
            _host.StreamOpened += () => _host.Broadcast(End, new { }); // after what the bridge itself says to a new stream
            _host.Start();
            _window = _host.RegisterWindow();
            _http = new HttpClient(new HttpClientHandler { CookieContainer = new CookieContainer() }) { BaseAddress = new Uri(_host.Origin) };
        }

        public void Dispose()
        {
            _http.Dispose();
            _host.Dispose();
            _f.Dispose();
        }

        [Theory]
        [InlineData("order_urgent_alert")]
        [InlineData("orders_changed")]
        [InlineData("order_deleted")]
        [InlineData("catalog.updated")]
        public async Task An_event_that_comes_while_the_page_loads_reaches_it_once(string type)
        {
            string document = await LoadAsync(boot: true);
            await SayAsync(type);
            Assert.Equal(1, Count(await HearAsync(document), type));
        }

        [Fact]
        public async Task An_event_that_comes_before_the_page_is_asked_for_reaches_it_once()
        {
            await LoadAsync(boot: true);
            _host.InvalidateAllDocuments(); // what App does at sign-in, right before it listens to the server
            await SayAsync("order_urgent_alert");
            string document = await LoadAsync();
            Assert.Equal(1, Count(await HearAsync(document), "order_urgent_alert"));
            Assert.Equal(0, Count(await HearAsync(document), "order_urgent_alert")); // a second stream gets nothing again
        }

        [Fact]
        public async Task An_alert_of_one_account_never_reaches_the_page_of_the_next()
        {
            await LoadAsync(boot: true);
            await SayAsync("order_urgent_alert");
            _f.ClearLogin();
            _host.InvalidateAllDocuments();
            _f.SignIn("mgr-1");
            _host.InvalidateAllDocuments();
            string heard = await HearAsync(await LoadAsync());
            Assert.Equal(0, Count(heard, "order_urgent_alert"));
            Assert.Equal(0, Count(heard, "session_revoked"));
        }

        [Fact]
        public async Task A_page_whose_account_lost_its_rights_while_it_loaded_hears_that_its_session_is_over()
        {
            string document = await LoadAsync(boot: true);
            await SayAsync("order_urgent_alert");
            _f.ClearLogin();
            string heard = await HearAsync(document);
            Assert.True(Count(heard, "session_revoked") > 0);
        }

        private Task SayAsync(string type) => _f.Bridge.HandleServerEventAsync(new ServerEventMessage
        {
            Type = type,
            OrderId = type == "catalog.updated" ? null : _f.Data.Orders.First().Id,
            EventId = type == "order_urgent_alert" ? 900 : null,
            AlertKind = type == "order_urgent_alert" ? "file_replaced" : null,
        });

        private async Task<string> LoadAsync(bool boot = false)
        {
            string page = await _http.GetStringAsync(boot ? _host.CreateBootUrl(_window) : "/ui/" + _window + "/");
            return Regex.Match(page, "<meta name=\"pw-document\" content=\"([^\"]*)\">").Groups[1].Value;
        }

        /// <summary>Everything on a new stream of the document up to the end mark.</summary>
        private async Task<string> HearAsync(string document)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, LocalWebHost.LifecycleStreamPath + "?window=" + _window + "&document=" + document);
            request.Headers.Add("Sec-Fetch-Site", "same-origin");
            using HttpResponseMessage response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var reader = new StreamReader(await response.Content.ReadAsStreamAsync());
            string all = string.Empty;
            while (!all.Contains(End))
            {
                Task<string> line = reader.ReadLineAsync();
                Assert.True(await Task.WhenAny(line, Task.Delay(5000)) == line, "no end mark after: " + all);
                all += line.Result + "\n";
            }
            return all;
        }

        private static int Count(string heard, string type) => Regex.Matches(heard, "^event: " + Regex.Escape(type) + "$", RegexOptions.Multiline).Count;
    }
}
