using System;
using System.CodeDom.Compiler;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using PrintWork.Core.Contracts;
using Xunit;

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

        /// <summary>Holds every response back without blocking the caller's thread, like a real network.</summary>
        public Task Gate { get; set; } = Task.CompletedTask;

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

            await Gate;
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

    /// <summary>Builds small window-less executables, so version checks and process starts need no real Desktop.
    /// They swallow every error: a crash dialog must never open on the test machine.</summary>
    internal static class TestExe
    {
        /// <summary>Replacer stand-in: notes that it started, sends a valid ready and stores the commit line it receives.</summary>
        public const string ReadyThenCommit = @"
            string run = System.IO.Path.GetDirectoryName(System.AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\'));
            System.IO.File.WriteAllText(System.IO.Path.Combine(run, ""started.txt""), ""1"");
            string nonce = System.Text.RegularExpressions.Regex.Match(System.IO.File.ReadAllText(System.IO.Path.Combine(run, ""journal.json"")),
                ""\""nonce\"":\\s*\""([0-9a-f]+)\"""").Groups[1].Value;
            var self = System.Diagnostics.Process.GetCurrentProcess();
            using (var input = new System.IO.StreamReader(new System.IO.Pipes.AnonymousPipeClientStream(System.IO.Pipes.PipeDirection.In, args[4])))
            using (var output = new System.IO.StreamWriter(new System.IO.Pipes.AnonymousPipeClientStream(System.IO.Pipes.PipeDirection.Out, args[6])))
            {
                output.Write(""{\""type\"":\""ready\"",\""run_id\"":\"""" + args[2] + ""\"",\""nonce\"":\"""" + nonce + ""\"",\""child_pid\"":"" + self.Id +
                    "",\""child_start_utc\"":\"""" + self.StartTime.ToUniversalTime().ToString(""o"") + ""\""}\n"");
                output.Flush();
                string line = input.ReadLine();
                System.IO.File.WriteAllText(System.IO.Path.Combine(run, ""commit.txt""), line ?? string.Empty);
            }";

        public static void Build(string path, string version, string body = "")
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using var compiler = CodeDomProvider.CreateProvider("CSharp");
            var options = new CompilerParameters(new[] { "System.dll", "System.Core.dll" }, path)
            {
                GenerateExecutable = true,
                CompilerOptions = "/target:winexe",
            };
            CompilerResults result = compiler.CompileAssemblyFromSource(options,
                "[assembly: System.Reflection.AssemblyInformationalVersion(\"" + version + "\")]\n" +
                "static class Program { static void Main(string[] args) { try {" + body + "} catch (System.Exception) { } } }");
            if (result.Errors.HasErrors)
            {
                throw new InvalidOperationException(result.Errors[0].ToString());
            }
        }
    }

    internal sealed class TempDirScope : IDisposable
    {
        private static readonly ConcurrentBag<string> Ended = new();

        static TempDirScope()
        {
            AppDomain.CurrentDomain.DomainUnload += (_, _) => Sweep();
            AppDomain.CurrentDomain.ProcessExit += (_, _) => Sweep();
        }

        public TempDirScope()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "pw-test-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public void Dispose()
        {
            Delete(Path);
            Ended.Add(Path);
        }

        /// <summary>Background work that outlives its test writes a log line, which brings the folder back.</summary>
        internal static void Sweep()
        {
            foreach (string path in Ended)
            {
                Delete(path);
            }
        }

        private static void Delete(string path)
        {
            try
            {
                if (Directory.Exists(path))
                {
                    Directory.Delete(path, recursive: true);
                }
            }
            catch
            {
                // Ignore cleanup error in temp directory.
            }
        }
    }

    public sealed class TempDirScopeTests
    {
        [Fact]
        public void Sweep_removes_a_folder_that_came_back_and_keeps_one_in_use()
        {
            using var inUse = new TempDirScope();
            var ended = new TempDirScope();
            ended.Dispose();
            Directory.CreateDirectory(Path.Combine(ended.Path, "logs"));

            TempDirScope.Sweep();

            Assert.False(Directory.Exists(ended.Path));
            Assert.True(Directory.Exists(inUse.Path));
        }
    }
}
