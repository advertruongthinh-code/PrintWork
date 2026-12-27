using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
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
        private readonly CookieContainer _cookies = new();
        private readonly string _window;

        public LoadingPageEventsTests()
        {
            _f.SignIn("coord-1");
            var backend = new CoreBridgeBackend(_f.Api, _f.Store, new UpdateService(_f.Api, _f.Store), () => null, () => { }, office: _f.Bridge);
            _host = PrintWork.Desktop.App.CreateWebHost(backend, () => false, new StartupOptions());
            _host.StreamOpened += () => _host.Broadcast(End, new { }); // after what the bridge itself says to a new stream
            _host.Start();
            _window = _host.RegisterWindow();
            _http = new HttpClient(new HttpClientHandler { CookieContainer = _cookies }) { BaseAddress = new Uri(_host.Origin) };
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

        /// <summary>Everything on a new stream of the document up to the end mark. By socket: HttpClient of .NET 4.8 may keep what it has until the next bytes come.</summary>
        private async Task<string> HearAsync(string document)
        {
            using var client = new TcpClient("127.0.0.1", _host.Port);
            NetworkStream stream = client.GetStream();
            byte[] request = Encoding.ASCII.GetBytes("GET " + LocalWebHost.LifecycleStreamPath + "?window=" + _window + "&document=" + document +
                " HTTP/1.1\r\nHost: 127.0.0.1:" + _host.Port + "\r\nCookie: " + _cookies.GetCookieHeader(new Uri(_host.Origin)) + "\r\nSec-Fetch-Site: same-origin\r\n\r\n");
            await stream.WriteAsync(request, 0, request.Length);
            string all = string.Empty;
            var buffer = new byte[4096];
            while (!all.Contains(End))
            {
                Task<int> read = stream.ReadAsync(buffer, 0, buffer.Length);
                Assert.True(await Task.WhenAny(read, Task.Delay(15000)) == read && read.Result > 0, "no end mark after: " + all);
                all += Encoding.UTF8.GetString(buffer, 0, read.Result);
            }
            return all;
        }

        private static int Count(string heard, string type) => Regex.Matches(heard, "^event: " + Regex.Escape(type) + "$", RegexOptions.Multiline).Count;
    }
}
