using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using PrintWork.Core.Contracts;
using PrintWork.Core.Services;
using PrintWork.Desktop.Resources;
using PrintWork.Desktop.Services;
using Xunit;

namespace PrintWork.Core.Tests
{
    /// <summary>The bridge behind its controller on the QA fixture orders, with a scripted workshop share and a server that can go away.</summary>
    internal sealed class BridgeFixture : IDisposable
    {
        public static readonly Guid Deployment = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee");
        private readonly bool _ownsFolder;
        private readonly ThumbnailFetchScheduler _thumbs;
        private readonly List<(string Name, JsonElement Data)> _pushed = new();
        private ActorInfo? _actor;
        private long _session;

        public BridgeFixture(Action<OfficeQaDatasetResult>? change = null, TempDirScope? folder = null)
        {
            _ownsFolder = folder is null;
            Folder = folder ?? new TempDirScope();
            Fixture = QaOrdersFixture.LoadEmbedded();
            Http = new OfficeBridgeTests.RecordingHandler(new QaOfficeServer(() =>
            {
                Data = Fixture.CreateDataset();
                change?.Invoke(Data);
                return Data;
            }, Fixture));
            Http.Override = _ => Away ? throw new HttpRequestException("away") : Reply?.Invoke(_);
            Store = new LocalConfigStore(Folder.Path);
            Api = new ApiClient(Store, "1.0.0", Http);
            _thumbs = new ThumbnailFetchScheduler(new ApiClientThumbnailTransport(Api), new ThumbnailByteCacheService(Store));
            var alerts = new AlertCatchUpService(Api);
            Workshop = new WorkshopDeliveryService(Api, Store, Probe, alerts);
            Bridge = new OfficeBridge(Api, Store, () => _actor, alerts, new OfficeDuplicateBatchService(Api, Store), _thumbs,
                DesktopLocalizationProvider.Instance, Native, () => Now, DelayAsync, Workshop);
            Native.WatchedRoot = _ => Folder.Path;
            Api.SessionInvalidated += (_, _) => Bridge.OnSessionInvalidated();
            Bridge.Push += (name, data) =>
            {
                lock (_pushed)
                {
                    _pushed.Add((name, JsonDocument.Parse(JsonSerializer.Serialize(data, data.GetType(), LocalResponse.JsonOptions)).RootElement.Clone()));
                }
            };
        }

        public TempDirScope Folder { get; }
        public QaOrdersFixture Fixture { get; }
        public OfficeQaDatasetResult Data { get; private set; } = new();
        public OfficeBridgeTests.RecordingHandler Http { get; }
        public LocalConfigStore Store { get; }
        public ApiClient Api { get; }
        public OfficeNative Native { get; } = new();
        public ShareProbe Probe { get; } = new();
        public WorkshopDeliveryService Workshop { get; }
        public OfficeBridge Bridge { get; }
        public DateTimeOffset Now { get; set; } = new(2026, 12, 25, 1, 0, 0, TimeSpan.Zero);
        public bool DocumentAlive { get; set; } = true;
        public bool Away { get; set; }
        public Func<HttpRequestMessage, HttpResponseMessage?>? Reply { get; set; }
        /// <summary>Every 15 s wait before an ack goes out again; the test ends it. Shorter waits are over at once.</summary>
        public List<TaskCompletionSource<bool>> Retries { get; } = new();

        private Task DelayAsync(TimeSpan span, CancellationToken ct)
        {
            if (span < TimeSpan.FromSeconds(15))
            {
                return Task.CompletedTask;
            }
            var turn = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            ct.Register(() => turn.TrySetCanceled());
            lock (Retries)
            {
                Retries.Add(turn);
            }
            return turn.Task;
        }

        public string OutboxPath(string username) => Store.GetOfflineOutboxPath(Deployment, username);

        /// <summary>False: the operator's WPF shell holds the session, as without --webui.</summary>
        public void SignIn(string actorId, bool open = true)
        {
            QaOrdersFixture.Actor actor = Fixture.Actors[actorId];
            SignInAs(actor.Username, actor.DisplayName, actor.Role, open);
        }

        public void SignInAs(string username, string displayName, string role, bool open = true)
        {
            _actor = new ActorInfo { Username = username, DisplayName = displayName, RoleCode = role };
            Http.Server.SignIn(username, displayName, role, ++_session);
            Api.SetBearerToken("t" + _session, Deployment, _session);
            _thumbs.ResetScope(Deployment, username);
            if (open)
            {
                Bridge.OpenWorkshop();
            }
        }

        /// <summary>What App does first when a session ends, before the login window opens.</summary>
        public void ClearLogin()
        {
            _actor = null;
            Bridge.EndSession();
        }

        public List<JsonElement> Pushed(string name)
        {
            lock (_pushed)
            {
                return _pushed.Where(p => p.Name == name).Select(p => p.Data).ToList();
            }
        }

        public void ClearPushed()
        {
            lock (_pushed)
            {
                _pushed.Clear();
            }
        }

        public static async Task WaitAsync(Func<bool> condition, string what)
        {
            for (int i = 0; i < 500; i++)
            {
                if (condition())
                {
                    return;
                }
                await Task.Delay(10);
            }
            Assert.Fail("Timed out: " + what);
        }

        public async Task<JsonElement> SendAsync(string method, string path, object? body, int status)
        {
            var backend = new CoreBridgeBackend(Api, Store, new UpdateService(Api, Store), () => null, () => { }, office: Bridge);
            LocalResponse response = await new NativeBridgeController(backend, (_, _) => DocumentAlive).HandleAsync(
                OfficeBridgeTests.Request(method, path, body is null ? null : JsonSerializer.Serialize(body)), CancellationToken.None);
            string text = Encoding.UTF8.GetString(response.Body);
            Assert.True(status == response.Status, $"{method} {path}: {response.Status} {text.Substring(0, Math.Min(300, text.Length))}");
            return text.Length == 0 ? default : JsonDocument.Parse(text).RootElement.Clone();
        }

        public async Task<string?> ErrorAsync(string method, string path, object? body, int status) =>
            (await SendAsync(method, path, body, status)).GetProperty("error_code").GetString();

        public void Dispose()
        {
            Workshop.Dispose();
            _thumbs.Dispose();
            Api.Dispose();
            if (_ownsFolder)
            {
                Folder.Dispose();
            }
        }

        internal sealed class ShareProbe : ILocalSmbProbe
        {
            public Func<string, LocalSmbCheckResult> Result { get; set; } = _ => LocalSmbCheckResult.Exists;
            public Task<LocalSmbCheckResult> CheckFileExistsAsync(string? relPath, TimeSpan? timeout = null, CancellationToken ct = default) =>
                Task.FromResult(Result(relPath ?? string.Empty));
            public bool OpenInExplorer(string? relPath) => false;
            public Task<bool> OpenInExplorerAsync(string? relPath, CancellationToken ct = default) => Task.FromResult(false);
            public string? BuildUncPath(string? relPath) => null;
        }
    }
}
