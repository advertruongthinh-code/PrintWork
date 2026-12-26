using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using PrintWork.Deployer.Core.Contracts;
using PrintWork.Deployer.Core.Services;
using PrintWork.Deployer.Remote.Nas;

namespace PrintWork.Deployer.Remote.Tests
{
    /// <summary>
    /// A DS923+ in memory: files with owner and mode, one server container, images, a database and the server's own HTTP answers.
    /// Commands change it the way the real scripts do, so a run can be cut at any command and the next Deployer sees what is really left.
    /// An unknown command throws: a new script has to be modelled here before a test can pass.
    /// </summary>
    internal sealed class StatefulNas : ISshSession
    {
        public const string Home = "/volume1/Setup/PrintWork";
        public const string State = Home + "/deploy-state";
        public const string Env = Home + "/.env";
        public const string Compose = Home + "/docker-compose.yml";
        public const string Production = Home + "/docker-compose.production.yml";
        public const string Mapping = Home + "/data/role-mapping.json";
        public const string Database = Home + "/data/printwork.db";
        public const string LockFile = "/var/lock/printwork-deployer.lock";
        public const string DeploymentId = "11111111-1111-4111-8111-111111111111";
        public const string ManagerSid = "S-1-5-21-1-2-3-1001";
        private const string Docker = "/usr/local/bin/docker";
        private static readonly string ServerId = new string('a', 64);

        public const string DefaultMapping =
            "{\"schema_version\":1,\"entries\":["
            + "{\"sid\":\"" + ManagerSid + "\",\"kind\":\"group\",\"role\":\"manager\",\"display_name_snapshot\":\"Administration Dept.\"},"
            + "{\"sid\":\"S-1-5-21-1-2-3-1002\",\"kind\":\"group\",\"role\":\"coordinator\",\"display_name_snapshot\":\"Office Dept.\"},"
            + "{\"sid\":\"S-1-5-21-1-2-3-1003\",\"kind\":\"group\",\"role\":\"operator\",\"display_name_snapshot\":\"Production Dept.\"}]}";

        public sealed class Node
        {
            public byte[] Bytes { get; set; } = Array.Empty<byte>();

            public int Uid { get; set; }

            public string Mode { get; set; } = "0600";

            public bool IsFolder { get; set; }

            public bool IsLink { get; set; }

            public string Text => new UTF8Encoding(false).GetString(Bytes);
        }

        public StatefulNas(int oldSchema = 7)
        {
            SchemaOf["1.0.0"] = oldSchema;
            foreach (string folder in new[] { Home, Home + "/data", Home + "/backup", Home + "/updates", Home + "/secrets", Home + "/tmp" })
            {
                Nodes[folder] = new Node { IsFolder = true, Uid = 1026, Mode = "0750" };
            }

            Put(Env, "APP_VERSION=1.0.0\nDEPLOYMENT_ID=" + DeploymentId + "\nPRINTWORK_UID=1026\nPRINTWORK_GID=100\nPUBLIC_LISTEN_ADDR=127.0.0.1:8080\n"
                + "MIN_SUPPORTED_VERSION=1.0.0\nTAILSCALE_LISTEN_ADDR=100.100.99.123:8080\nWORKSHOP_PROXY_TAILSCALE_IP=100.111.97.82\n", "0600");
            Put(Compose, "old compose", "0644");
            Put(Production, "old overlay", "0644");
            Put(Mapping, DefaultMapping, "0640");
            Put(Home + "/updates/release-manifest.json", "{\"latest_version\":\"1.0.0\",\"min_supported_version\":\"1.0.0\"}", "0644");
            Db = (DeploymentId, oldSchema, 0, "order-1");
            Images.Add("printwork-server:1.0.0");
            Images.Add("printwork-thumbs:1.0.0");
            Container = "1.0.0";
            Start();
        }

        public SortedDictionary<string, Node> Nodes { get; } = new SortedDictionary<string, Node>(StringComparer.Ordinal);

        public HashSet<string> Images { get; } = new HashSet<string>(StringComparer.Ordinal);

        /// <summary>Highest database schema each server version can open; starting it migrates the database to that.</summary>
        public Dictionary<string, int> SchemaOf { get; } = new Dictionary<string, int>(StringComparer.Ordinal) { ["1.1.0"] = 8 };

        /// <summary>Version of the server container; null when there is no container.</summary>
        public string? Container { get; set; }

        public bool Running { get; set; }

        /// <summary>The compose project the server container belongs to.</summary>
        public string Project { get; set; } = Home;

        /// <summary>The rights the server works with; null when it could not load any.</summary>
        public string? LoadedMapping { get; set; }

        /// <summary>The server version whose health has no role_mapping at all, as v1.0.0.</summary>
        public string? SilentVersion { get; set; }

        /// <summary>What the server says about its own database.</summary>
        public bool DbOk { get; set; } = true;

        public DateTime Clock { get; set; } = new DateTime(2026, 12, 25, 13, 0, 0, DateTimeKind.Utc);

        public List<RemoteCommand> Commands { get; } = new List<RemoteCommand>();

        /// <summary>Called with the command index before (false) and after (true) its effect; it may throw to cut the run there.</summary>
        public Action<int, bool>? Intercept { get; set; }

        /// <summary>This command answers exit 1 without any effect.</summary>
        public int? FailAt { get; set; }

        /// <summary>Runs right after a server start, with the version that started.</summary>
        public Action<string>? OnStart { get; set; }

        /// <summary>The server's answer to every login, as when it cannot reach the domain; null for a normal login.</summary>
        public string? LoginError { get; set; }

        /// <summary>How often a backup file was opened in a way that could write to it.</summary>
        public int WritableBackupOpens { get; private set; }

        public (string Id, int Schema, int Pending, string Orders) Db
        {
            get => ReadDb(Database);
            set => Put(Database, value.Id + "|" + value.Schema.ToString(CultureInfo.InvariantCulture) + "|" + value.Pending.ToString(CultureInfo.InvariantCulture) + "|" + value.Orders, "0640");
        }

        public void Put(string path, string text, string mode = "0600", int uid = 1026) =>
            Nodes[path] = new Node { Bytes = new UTF8Encoding(false).GetBytes(text), Uid = uid, Mode = mode };

        public string? Text(string path) => Nodes.TryGetValue(path, out Node? n) && !n.IsFolder ? n.Text : null;

        public static string Sha(byte[] bytes)
        {
            using SHA256 sha = SHA256.Create();
            return string.Concat(sha.ComputeHash(bytes).Select(b => b.ToString("x2", CultureInfo.InvariantCulture)));
        }

        /// <summary>Everything a Deployer could have changed, except the lock and the log lines.</summary>
        public string Fingerprint() =>
            string.Join("\n", Nodes.Where(n => !n.Key.StartsWith(LockFile, StringComparison.Ordinal) && !n.Key.EndsWith("/deploy.log", StringComparison.Ordinal))
                .Select(n => n.Key + " " + n.Value.Uid + " " + n.Value.Mode + " " + Sha(n.Value.Bytes)))
            + "\ncontainer=" + Container + " running=" + Running + " images=" + string.Join(",", Images.OrderBy(i => i, StringComparer.Ordinal));

        public IReadOnlyList<DeploymentJournalRecord> Journals() =>
            Nodes.Where(n => n.Key.StartsWith(State + "/journal-", StringComparison.Ordinal)).Select(n => DeploymentJournalRecord.Parse(n.Value.Text)).ToArray();

        public Task<CommandResult> RunAsync(RemoteCommand cmd, CancellationToken ct) => Task.FromResult(Step(cmd, ct, () => Execute(cmd)));

        public Task UploadAsync(string localPath, string remotePath, CancellationToken ct)
        {
            Step(new RemoteCommand("upload", new[] { remotePath }), ct, () =>
            {
                Nodes[remotePath] = new Node { Bytes = File.ReadAllBytes(localPath), Uid = 1026 };
                return FakeSshSession.Ok();
            });
            return Task.CompletedTask;
        }

        public Task<string> ReadAllTextAsync(string remotePath, CancellationToken ct) => throw new NotSupportedException();

        private CommandResult Step(RemoteCommand cmd, CancellationToken ct, Func<CommandResult> effect)
        {
            ct.ThrowIfCancellationRequested();
            int index = Commands.Count;
            Commands.Add(cmd);
            Intercept?.Invoke(index, false);
            CommandResult r = FailAt == index ? FakeSshSession.Exit(1) : effect();
            Intercept?.Invoke(index, true);
            return r;
        }

        private CommandResult Execute(RemoteCommand c)
        {
            switch (c.Program)
            {
                case "sh":
                    return Sh(c, c.Args[1], c.Args.Skip(3).ToArray());
                case "install":
                    Nodes[c.Args.Last()] = new Node { IsFolder = true, Mode = c.Args[2], Uid = int.Parse(c.Args[4], CultureInfo.InvariantCulture) };
                    return FakeSshSession.Ok();
                case "rm":
                    foreach (string path in Nodes.Keys.Where(k => k == c.Args[1] || (c.Args[0] == "-rf" && k.StartsWith(c.Args[1] + "/", StringComparison.Ordinal))).ToArray())
                    {
                        Nodes.Remove(path);
                    }

                    return FakeSshSession.Ok();
                case "sha256sum":
                    return Nodes.TryGetValue(c.Args[0], out Node? hashed) ? FakeSshSession.Ok(Sha(hashed.Bytes) + "  " + c.Args[0] + "\n") : FakeSshSession.Exit(1);
                case "curl":
                    return Curl(new Uri(c.Args.Last()).AbsolutePath);
                case Docker:
                    return RunDocker(c.Args);
                case "sqlite3":
                    return Sql(c.Args[0], c.Args[1]);
                case "date":
                    return FakeSshSession.Ok(((long)(Clock - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds).ToString(CultureInfo.InvariantCulture) + "\n");
                case "hostname":
                    return FakeSshSession.Ok("NAS\n");
                case "true":
                    return FakeSshSession.Ok();
                case "grep":
                    return FakeSshSession.Ok(string.Join("\n", (Text(c.Args.Last()) ?? string.Empty).Split('\n')
                        .Where(l => System.Text.RegularExpressions.Regex.IsMatch(l, c.Args[1]))));
                case "/usr/local/bin/ldbsearch":
                    return Directory(c.Args);
                default:
                    // The ACL, share and Tailscale tools: the Deployer treats a failure as "could not be checked".
                    return c.Program.StartsWith("/", StringComparison.Ordinal) ? FakeSshSession.Exit(1) : throw new NotSupportedException("unknown command " + c.Program);
            }
        }

        private CommandResult Sh(RemoteCommand c, string script, string[] a)
        {
            // Without sudo nothing below the root-only deploy-state can be reached.
            if (!c.Elevate && a.Any(p => p.StartsWith(State + "/", StringComparison.Ordinal)))
            {
                return FakeSshSession.Exit(1);
            }

            Nodes.TryGetValue(a[0], out Node? first);
            if (script == NasShell.MakeStateScript)
            {
                if (first is not null && (first.IsLink || !first.IsFolder || first.Uid != int.Parse(a[1], CultureInfo.InvariantCulture)))
                {
                    foreach (string path in Nodes.Keys.Where(k => k == a[0] || k.StartsWith(a[0] + "/", StringComparison.Ordinal)).ToArray())
                    {
                        Nodes[a[0] + ".before-" + Clock.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture) + path.Substring(a[0].Length)] = Nodes[path];
                        Nodes.Remove(path);
                    }
                }

                Nodes[a[0]] = new Node { IsFolder = true, Mode = "0700", Uid = int.Parse(a[1], CultureInfo.InvariantCulture) };
                return FakeSshSession.Ok();
            }

            if (script == NasShell.StateTrustScript)
            {
                return first is null ? FakeSshSession.Exit(3)
                    : first.IsFolder && !first.IsLink && first.Uid == 0 && first.Mode == "0700" ? FakeSshSession.Ok() : FakeSshSession.Exit(5);
            }

            if (script == NasShell.WriteStateScript)
            {
                byte[] bytes = new UTF8Encoding(false).GetBytes(c.Stdin!);
                if (first?.IsLink == true || !Nodes.TryGetValue(Parent(a[0]), out Node? dir) || !dir.IsFolder || dir.IsLink || dir.Uid != 0 || dir.Mode != "0700")
                {
                    return FakeSshSession.Exit(4);
                }

                if (Sha(bytes) != a[1])
                {
                    return FakeSshSession.Exit(5);
                }

                Nodes[a[0]] = new Node { Bytes = bytes, Mode = "0600", Uid = int.Parse(a[2], CultureInfo.InvariantCulture) };
                return FakeSshSession.Ok();
            }

            if (script == NasShell.CopyScript)
            {
                return !Nodes.TryGetValue(a[3], out Node? from) ? FakeSshSession.Exit(3)
                    : from.IsLink || from.IsFolder ? FakeSshSession.Exit(4) : Install(from.Bytes, a[4], a[0], a[1]);
            }

            if (script == NasShell.MoveScript)
            {
                if (Nodes.ContainsKey(a[1]))
                {
                    return FakeSshSession.Exit(4);
                }

                Nodes[a[1]] = Nodes[a[0]];
                Nodes.Remove(a[0]);
                return FakeSshSession.Ok();
            }

            if (script == NasShell.SecureScript)
            {
                if (first is null || first.IsLink || first.IsFolder)
                {
                    return FakeSshSession.Exit(4);
                }

                first.Uid = int.Parse(a[1], CultureInfo.InvariantCulture);
                first.Mode = a[3];
                return FakeSshSession.Ok();
            }

            if (script == NasShell.ReadAutoCloseScript)
            {
                string installed = EnvValue("MONTHLY_AUTO_CLOSE");
                return installed is "" or "true" or "false" ? FakeSshSession.Ok(installed + "\n") : FakeSshSession.Exit(4);
            }

            if (script.Contains("exit 44"))
            {
                return first is null ? FakeSshSession.Exit(44) : FakeSshSession.Ok(first.Text);
            }

            if (script.Contains("flock"))
            {
                if ((first is null ? "missing" : Sha(first.Bytes)) != a[1])
                {
                    return FakeSshSession.Exit(75);
                }

                if (a[2] == "release")
                {
                    Nodes.Remove(a[0]);
                }
                else
                {
                    Put(a[0], c.Stdin!, "0600", 0);
                }

                return FakeSshSession.Ok();
            }

            if (script.StartsWith("[ -e \"$1\" ] && exit 0", StringComparison.Ordinal))
            {
                return FakeSshSession.Exit(first is null ? 3 : 0);
            }

            if (script.StartsWith("[ -d \"$1\" ] && exit 0", StringComparison.Ordinal) || script.Contains(".pw-probe-src-"))
            {
                return FakeSshSession.Ok();
            }

            if (script.Contains("head -c \"$2\"") || script.Contains("tail -c"))
            {
                return first is null ? FakeSshSession.Exit(3) : FakeSshSession.Ok(first.Text);
            }

            if (script.StartsWith("mkdir -m", StringComparison.Ordinal))
            {
                if (Nodes.ContainsKey(a[1]))
                {
                    return FakeSshSession.Exit(1);
                }

                Nodes[a[1]] = new Node { IsFolder = true, Mode = a[0], Uid = c.Elevate ? 0 : 1026 };
                return FakeSshSession.Ok();
            }

            if (script.Contains("grep -q"))
            {
                return FakeSshSession.Exit(EnvValue(a[1]).Length > 0 ? 0 : 3);
            }

            if (script.Contains(".pw-env."))
            {
                Put(a[0], c.Stdin!, "0600");
                return FakeSshSession.Ok();
            }

            if (script.Contains("wc -c"))
            {
                return first is null ? FakeSshSession.Exit(1) : FakeSshSession.Ok(first.Bytes.Length.ToString(CultureInfo.InvariantCulture) + "\n");
            }

            if (script.Contains("ls -1A"))
            {
                return first is null ? FakeSshSession.Exit(3)
                    : FakeSshSession.Ok(string.Concat(Nodes.Keys.Where(k => k.StartsWith(a[0] + "/", StringComparison.Ordinal) && k.IndexOf('/', a[0].Length + 1) < 0)
                        .Select(k => k.Substring(a[0].Length + 1) + "\n")));
            }

            if (script.Contains("cat > \"$1\" && ok=1"))
            {
                Put(a[0], c.Stdin!, "0600");
                return FakeSshSession.Ok();
            }

            if (script.Contains("rm -f \"$4\""))
            {
                CommandResult installed = Install(Nodes[a[3]].Bytes, a[4], a[0], a[1]);
                Nodes.Remove(a[3]);
                return installed;
            }

            if (script.Contains("stat -c '%F|%s|%Y|%n'"))
            {
                return FakeSshSession.Ok(string.Concat(Nodes.Where(n => Parent(n.Key) == a[0])
                    .Select(n => (n.Value.IsFolder ? "directory|" : "regular file|") + n.Value.Bytes.Length + "|1766660000|" + n.Key + "\n")));
            }

            if (script.Contains("mv -f -- \"$1\" \"$2\""))
            {
                Nodes[a[1]] = Nodes[a[0]];
                Nodes.Remove(a[0]);
                return FakeSshSession.Ok();
            }

            if (script.Contains("DEPLOYMENT_ID=\" id"))
            {
                Put(a[0], System.Text.RegularExpressions.Regex.Replace(first!.Text, "(?m)^DEPLOYMENT_ID=.*$", "DEPLOYMENT_ID=" + a[1]), first.Mode);
                return FakeSshSession.Ok();
            }

            if (script.Contains("readlink -f -- \"$2\""))
            {
                return FakeSshSession.Exit(Nodes.TryGetValue(a[1], out Node? ordinary) && !ordinary.IsLink && ordinary.IsFolder == (a[0] == "-d") ? 0 : 1);
            }

            if (script.Contains(">> \"$log\""))
            {
                Put(a[0] + "/deploy.log", (Text(a[0] + "/deploy.log") ?? string.Empty) + a[1] + " operation=" + a[2] + "\n", "0600", 0);
                return FakeSshSession.Ok();
            }

            throw new NotSupportedException("unknown script: " + script);
        }

        private CommandResult Install(byte[] bytes, string target, string mode, string uid)
        {
            Nodes[target] = new Node { Bytes = bytes, Mode = mode, Uid = int.Parse(uid, CultureInfo.InvariantCulture) };
            return FakeSshSession.Ok();
        }

        private CommandResult RunDocker(IReadOnlyList<string> a)
        {
            var noContainer = FakeSshSession.WithStderr(1, string.Empty, "Error: No such object: printwork-server");
            switch (a[0])
            {
                case "inspect":
                    string format = a[4];
                    return Container is null ? noContainer
                        : format.Contains("State.Running") ? FakeSshSession.Ok(Running ? "true\n" : "false\n")
                        : format.Contains("Config.Image") ? FakeSshSession.Ok("printwork-server:" + Container + "\n")
                        : format.Contains(".Mounts") ? FakeSshSession.Ok(Home + "/data\n")
                        : FakeSshSession.Ok(ServerId + "|" + Project + "\n");
                case "image":
                    return FakeSshSession.Exit(Images.Contains(a.Last()) ? 0 : 1);
                case "load":
                    if (!Nodes.ContainsKey(a.Last()))
                    {
                        return FakeSshSession.Exit(1);
                    }

                    string loaded = a.Last().Contains("/printwork-server-") ? "printwork-server:1.1.0" : "printwork-thumbs:1.1.0";
                    Images.Add(loaded);
                    return FakeSshSession.Ok("Loaded image: " + loaded + "\n");
                case "rmi":
                    return a.Last() == "printwork-server:" + Container || !Images.Remove(a.Last()) ? FakeSshSession.Exit(1) : FakeSshSession.Ok();
                case "stop":
                    Running = false;
                    return Container is null ? noContainer : FakeSshSession.Ok();
                case "rm" when Container is not null && a.Last() == ServerId:
                    Container = null;
                    Running = false;
                    return FakeSshSession.Ok();
                case "start":
                case "restart":
                    if (Container is null)
                    {
                        return noContainer;
                    }

                    Start();
                    return FakeSshSession.Ok();
                case "ps":
                    return FakeSshSession.Ok(Container is null ? string.Empty : a.Contains("{{.Names}}") ? "printwork-server\n" : ServerId + "|printwork-server\n");
                case "compose":
                    if (Text(Env) is null || Text(Compose) is null)
                    {
                        return FakeSshSession.Exit(1);
                    }

                    if (a.Contains("up"))
                    {
                        string version = EnvValue("APP_VERSION");
                        if (!Images.Contains("printwork-server:" + version))
                        {
                            return FakeSshSession.Exit(1);
                        }

                        Container = version;
                        Start();
                    }

                    return FakeSshSession.Ok();
                case "exec":
                    return Running ? Sql(a[3], a[4]) : FakeSshSession.Exit(1);
                case "run":
                    int at = a.ToList().IndexOf("--entrypoint") + 1;
                    string entrypoint = a[at++];
                    while (a[at] == "-v")
                    {
                        at += 2;
                    }

                    return !Images.Contains(a[at]) ? FakeSshSession.Exit(125)
                        : entrypoint == "sqlite3" ? Sql(a[a.Count - 2], a[a.Count - 1])
                        : FakeSshSession.Ok("PW_XUATFILE_READ=ok\nPW_SANXUAT_WRITE=ok\nPW_FICLONE=ok\nPW_DATA_WRITE=ok\nPW_DATA_READ=ok\n");
                default:
                    throw new NotSupportedException("unknown docker command " + a[0]);
            }
        }

        private void Start()
        {
            // SQLite replays a log that lies next to the database, whichever database that is.
            if (Text(Database + "-wal") is string log)
            {
                Put(Database, log, "0640");
                Nodes.Remove(Database + "-wal");
            }

            int schema = SchemaOf[Container!];
            if (Text(Database) is null)
            {
                Db = (EnvValue("DEPLOYMENT_ID"), schema, 0, string.Empty);
            }

            // A server that is older than the database refuses to run; a newer one migrates it.
            Running = Db.Schema <= schema;
            if (Running)
            {
                Db = (Db.Id, schema, 0, Db.Orders);
                LoadedMapping = Text(Mapping);
                OnStart?.Invoke(Container!);
            }
        }

        /// <summary>What a manager's PUT does on the running server: the file and the loaded copy change together.</summary>
        public void SaveMappingOnTheServer(string json)
        {
            Put(Mapping, json, "0640");
            LoadedMapping = json;
        }

        private CommandResult Sql(string database, string sql)
        {
            string path = database.StartsWith("file:", StringComparison.Ordinal) ? database.Substring(5, database.IndexOf('?') - 5) : database;
            path = path.StartsWith("/data/", StringComparison.Ordinal) || path.StartsWith("/backup/", StringComparison.Ordinal) ? Home + path : path;
            if (path.StartsWith(Home + "/backup/", StringComparison.Ordinal) && !database.EndsWith("?mode=ro&immutable=1", StringComparison.Ordinal))
            {
                WritableBackupOpens++;
            }

            if (Text(path) is null)
            {
                return FakeSshSession.Exit(1);
            }

            var db = ReadDb(path);
            if (sql.StartsWith(".backup '", StringComparison.Ordinal))
            {
                string target = sql.Substring(9).TrimEnd('\'');
                Put(target.StartsWith("/backup/", StringComparison.Ordinal) ? Home + target : target, Text(path)!, "0644");
                return FakeSshSession.Ok();
            }

            return sql.Contains("journal_mode=DELETE") ? FakeSshSession.Ok()
                : sql.Contains("user_version") ?FakeSshSession.Ok(db.Schema.ToString(CultureInfo.InvariantCulture) + "\n")
                : sql.Contains("integrity_check") ? FakeSshSession.Ok("ok\n")
                : sql.Contains("deployment_id") ? FakeSshSession.Ok(db.Id + "\n")
                : sql.Contains("role_mapping_change") ? (db.Schema < 8 ? FakeSshSession.Exit(1) : FakeSshSession.Ok(db.Pending.ToString(CultureInfo.InvariantCulture) + "\n"))
                : throw new NotSupportedException("unknown sql " + sql);
        }

        private (string Id, int Schema, int Pending, string Orders) ReadDb(string path)
        {
            string[] f = Text(path)!.Split('|');
            return (f[0], int.Parse(f[1], CultureInfo.InvariantCulture), int.Parse(f[2], CultureInfo.InvariantCulture), f[3]);
        }

        private CommandResult Curl(string path)
        {
            if (!Running)
            {
                return FakeSshSession.Exit(7);
            }

            RoleMappingFile? mapping = LoadedMapping is null ? null : RoleMappingFile.Parse(LoadedMapping);
            string hash = mapping?.CanonicalHash() ?? string.Empty;
            string count = (mapping?.Entries.Count ?? 0).ToString(CultureInfo.InvariantCulture);
            string body;
            switch (path)
            {
                case "/api/health":
                    body = "{\"db_ok\":" + (DbOk ? "true" : "false") + ",\"manifest_ok\":true," + (Container == SilentVersion ? string.Empty : "\"role_mapping\":{\"loaded\":" + (mapping is null ? "false" : "true")
                        + ",\"entries\":" + count + ",\"hash_prefix\":\"" + (hash.Length > 0 ? hash.Substring(0, 8) : string.Empty) + "\"},") + "\"deployment_id\":\"" + Db.Id + "\",\"server_version\":\"" + Container + "\"}";
                    break;
                case "/api/auth/login" when LoginError is not null:
                    return Http(503, "{\"error_code\":\"" + LoginError + "\"}");
                case "/api/auth/login":
                    PrintWorkRole? role = mapping?.Resolve(new[] { ManagerSid }).Role;
                    if (role is null)
                    {
                        return Http(403, "{\"error_code\":\"ad_role_unmapped\"}");
                    }

                    body = "{\"token\":\"t\",\"actor\":{\"role_code\":\"" + RoleMappingFile.RoleName(role.Value) + "\"}}";
                    break;
                case "/api/admin/role-mapping":
                    body = "{\"schema_version\":1,\"revision\":\"" + SnapshotService.ComputeRevision(LoadedMapping!) + "\",\"hash\":\"" + hash + "\",\"entries\":["
                        + string.Join(",", Enumerable.Repeat("{}", mapping!.Entries.Count)) + "]}";
                    break;
                case "/api/auth/logout":
                    body = "{}";
                    break;
                case "/api/version":
                    // The client download of P9 needs the release key, so it always fails here and the run ends as KeptNewVersion.
                    return Http(404, "{}");
                default:
                    throw new NotSupportedException("unknown request " + path);
            }

            return Http(200, body);
        }

        private static CommandResult Http(int status, string body) => FakeSshSession.Ok(body + "\n__PW_STATUS__" + status.ToString(CultureInfo.InvariantCulture));

        private static CommandResult Directory(IReadOnlyList<string> a)
        {
            const string user = "dn: CN=qa,OU=Staff,DC=adver-tt,DC=local\nsAMAccountName: qa\nobjectSid: S-1-5-21-1-2-3-2001\n";
            if (a.Contains("tokenGroups"))
            {
                return FakeSshSession.Ok(user + "tokenGroups: " + ManagerSid + "\n");
            }

            if (a.Contains("(objectClass=user)"))
            {
                return FakeSshSession.Ok(user);
            }

            return a.Contains("(objectClass=group)")
                ? FakeSshSession.Ok(string.Join("\n", new[] { ("Administration Dept.", "1001"), ("Office Dept.", "1002"), ("Production Dept.", "1003") }.Select(g =>
                    "dn: CN=" + g.Item1 + ",DC=adver-tt,DC=local\nsAMAccountName: " + g.Item1 + "\nobjectSid: S-1-5-21-1-2-3-" + g.Item2 + "\n")))
                : FakeSshSession.Exit(1);
        }

        private string EnvValue(string key) =>
            (Text(Env) ?? string.Empty).Split('\n').Where(l => l.StartsWith(key + "=", StringComparison.Ordinal)).Select(l => l.Substring(key.Length + 1)).FirstOrDefault() ?? string.Empty;

        private static string Parent(string path) => path.Substring(0, path.LastIndexOf('/'));
    }
}
