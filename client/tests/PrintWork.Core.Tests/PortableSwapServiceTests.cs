using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using PrintWork.Core.Contracts;
using PrintWork.Core.Services;
using PrintWork.Desktop.Services;
using PrintWork.Launcher;
using Xunit;

namespace PrintWork.Core.Tests
{
    public sealed class PortableSwapServiceTests
    {
        private sealed class SimulatedPowerLoss : Exception
        {
        }

        private sealed class Fixture : IDisposable
        {
            private readonly TempDirScope _tmp = new();
            private readonly RSACryptoServiceProvider _rsa = new(3072, new CspParameters(24)) { PersistKeyInCsp = false };
            private readonly Dictionary<string, string> _packages = new();

            public Fixture(bool launcherLayout = true)
            {
                Store = new LocalConfigStore(Path.Combine(_tmp.Path, "data"));
                Root = Path.Combine(_tmp.Path, "PrintWork");
                if (launcherLayout)
                {
                    Directory.CreateDirectory(Path.Combine(Root, "app-1.0.0"));
                    File.WriteAllText(Path.Combine(Root, "app-1.0.0", PortableLayout.AppExeName), "v1.0.0");
                    File.WriteAllText(Path.Combine(Root, PortableLayout.LauncherFileName), "launcher-original");
                    File.WriteAllText(Path.Combine(Root, PortableLayout.CurrentFileName),
                        "{\"format_version\":1,\"current\":\"app-1.0.0\",\"previous\":null}");
                }
                else
                {
                    Directory.CreateDirectory(Root);
                    File.WriteAllText(Path.Combine(Root, PortableLayout.AppExeName), "flat-v1.0.0");
                }
                PublicKey = _rsa.ToXmlString(includePrivateParameters: false);
            }

            public LocalConfigStore Store { get; }
            public string Root { get; }
            public string Temp => _tmp.Path;
            public string PublicKey { get; }

            public (string Package, ReleaseManifestResponse Manifest) Package(string version, bool tamper = false)
            {
                string path = Path.Combine(_tmp.Path, $"PrintWork-Portable-{version}-x64.zip");
                using (var file = new FileStream(path, FileMode.Create))
                using (var zip = new ZipArchive(file, ZipArchiveMode.Create))
                {
                    Write(zip, PortableLayout.AppExeName, "v" + version);
                    Write(zip, PortableLayout.LauncherFileName, "launcher-" + version);
                    Write(zip, "vi/PrintWork.Desktop.resources.dll", "res");
                }
                return Sign(path, version, tamper);
            }

            /// <summary>Zips a folder the way release.yml packs the Portable build.</summary>
            public (string Package, ReleaseManifestResponse Manifest) PackageFromDirectory(string dir, string version)
            {
                string path = Path.Combine(_tmp.Path, $"PrintWork-Portable-{version}-x64.zip");
                ZipFile.CreateFromDirectory(dir, path, CompressionLevel.Fastest, includeBaseDirectory: false);
                return Sign(path, version, tamper: false);
            }

            private (string Package, ReleaseManifestResponse Manifest) Sign(string path, string version, bool tamper)
            {
                _packages[version] = path;
                string sha = UpdateService.ComputeFileSha256Hex(path);
                byte[] signature = _rsa.SignData(Encoding.UTF8.GetBytes($"{version}:{sha}"), CryptoConfig.MapNameToOID("SHA256")!);
                if (tamper)
                {
                    signature[0] ^= 0xFF;
                }
                return (path, new ReleaseManifestResponse
                {
                    LatestVersion = version,
                    MinSupportedVersion = "1.0.0",
                    Sha256 = sha,
                    Signature = Convert.ToBase64String(signature),
                });
            }

            /// <summary>Starts a run with its package in the run folder, where the replacer and startup recovery read it.</summary>
            public PortableSwapJournal Begin(PortableSwapService swap, ReleaseManifestResponse manifest)
            {
                PortableSwapJournal journal = swap.BeginRun(Root, new PortablePackageInfo { Version = "1.0.0" },
                    new PortablePackageInfo { Version = manifest.LatestVersion, Sha256 = manifest.Sha256 });
                File.Copy(_packages[manifest.LatestVersion], swap.PackagePath(journal.RunId), overwrite: true);
                return journal;
            }

            public IReadOnlyList<PortableSwapJournal>? Startup(bool otherSessionAlive = false, string? appDir = null)
                => PortableUpdateHandoff.RecoverAtStartup(Root, new PortableSwapService(Store, appDir), otherSessionAlive);

            public void AddVersionFolder(string name)
            {
                Directory.CreateDirectory(Path.Combine(Root, name));
                File.WriteAllText(Path.Combine(Root, name, PortableLayout.AppExeName), name);
            }

            public string? ActiveExeText()
            {
                string? dir = PortableLayout.ResolveAppDirectory(Root);
                return dir is null ? null : File.ReadAllText(Path.Combine(dir, PortableLayout.AppExeName));
            }

            public string[] LeftoverWorkDirs()
                => Directory.GetDirectories(Root, ".*").Select(Path.GetFileName).ToArray()!;

            public void Dispose()
            {
                _rsa.Dispose();
                _tmp.Dispose();
            }

            private static void Write(ZipArchive zip, string name, string content)
            {
                using var writer = new StreamWriter(zip.CreateEntry(name).Open());
                writer.Write(content);
            }
        }

        [Fact]
        public void ApplySwitchesCurrentKeepsPreviousAndNeverReplacesTheLauncher()
        {
            using var fx = new Fixture();
            var swap = new PortableSwapService(fx.Store);
            var (package, manifest) = fx.Package("1.1.0");
            PortableSwapJournal journal = fx.Begin(swap, manifest);

            Assert.Equal(PortableSwapPhase.Done, swap.Apply(journal, package, manifest, fx.PublicKey));

            PortableLayout.CurrentPointer pointer = PortableLayout.ReadCurrent(fx.Root)!;
            Assert.Equal("app-1.1.0", pointer.Current);
            Assert.Equal("app-1.0.0", pointer.Previous);
            Assert.Equal("v1.1.0", fx.ActiveExeText());
            Assert.Equal("launcher-original", File.ReadAllText(Path.Combine(fx.Root, PortableLayout.LauncherFileName)));
            Assert.Empty(fx.LeftoverWorkDirs());
            Assert.Equal(PortableSwapPhase.Done, swap.LoadJournal(journal.RunId, fx.Root)!.CompletedPhase);

            swap.CleanupFinishedRuns(fx.Root);
            Assert.False(Directory.Exists(swap.RunDirectory(journal.RunId)));
        }

        [Fact]
        public void ReplacerEntryTakesTheTargetOnlyFromAMatchingJournal()
        {
            using var fx = new Fixture();
            var swap = new PortableSwapService(fx.Store);
            var (package, manifest) = fx.Package("1.1.0");
            PortableSwapJournal journal = fx.Begin(swap, manifest);
            File.Copy(package, swap.PackagePath(journal.RunId), overwrite: true);
            swap.SaveManifest(journal.RunId, manifest);

            Assert.Equal(PortableSwapPhase.NeedsIntervention, swap.ApplyRun("../" + journal.RunId, fx.Root, fx.PublicKey));
            Assert.Equal(PortableSwapPhase.NeedsIntervention, swap.ApplyRun(journal.RunId, fx.Root + "-other", fx.PublicKey));
            Assert.Equal("v1.0.0", fx.ActiveExeText());

            Assert.Equal(PortableSwapPhase.Done, swap.ApplyRun(journal.RunId, fx.Root, fx.PublicKey));
            Assert.Equal("v1.1.0", fx.ActiveExeText());
            Assert.Equal(PortableSwapPhase.Done, swap.ApplyRun(journal.RunId, fx.Root, fx.PublicKey));
            Assert.Equal("v1.1.0", fx.ActiveExeText());
        }

        [Fact]
        public void BadSignatureOrMismatchedJournalChangesNothing()
        {
            using var fx = new Fixture();
            var swap = new PortableSwapService(fx.Store);
            var (tampered, tamperedManifest) = fx.Package("1.1.0", tamper: true);
            Assert.Equal(PortableSwapPhase.RolledBack, swap.Apply(fx.Begin(swap, tamperedManifest), tampered, tamperedManifest, fx.PublicKey));

            var (package, manifest) = fx.Package("1.2.0");
            PortableSwapJournal other = swap.BeginRun(fx.Root, new PortablePackageInfo { Version = "1.0.0" },
                new PortablePackageInfo { Version = "1.2.0", Sha256 = new string('0', 64) });
            Assert.Equal(PortableSwapPhase.RolledBack, swap.Apply(other, package, manifest, fx.PublicKey));

            Assert.Equal("app-1.0.0", PortableLayout.ReadCurrent(fx.Root)!.Current);
            Assert.Equal("v1.0.0", fx.ActiveExeText());
            Assert.Empty(fx.LeftoverWorkDirs());
        }

        [Theory]
        [InlineData(PortableSwapPhase.Staged, "v1.0.0")]
        [InlineData(PortableSwapPhase.NewMoved, "v1.1.0")]
        [InlineData(PortableSwapPhase.Verified, "v1.1.0")]
        public void PowerLossAfterEachStepLeavesARunnableVersionAndStartupRecoveryIsIdempotent(
            PortableSwapPhase lossAfter, string activeAfterRecovery)
        {
            using var fx = new Fixture();
            var swap = new PortableSwapService(fx.Store) { AfterStep = phase => { if (phase == lossAfter) throw new SimulatedPowerLoss(); } };
            var (package, manifest) = fx.Package("1.1.0");
            PortableSwapJournal journal = fx.Begin(swap, manifest);

            Assert.Throws<SimulatedPowerLoss>(() => swap.Apply(journal, package, manifest, fx.PublicKey));
            Assert.NotNull(fx.ActiveExeText());
            Assert.Equal(lossAfter, Assert.Single(new PortableSwapService(fx.Store).FindRuns(fx.Root)).CompletedPhase);

            Assert.Empty(fx.Startup()!);
            Assert.Empty(fx.Startup()!);
            Assert.False(Directory.Exists(swap.RunDirectory(journal.RunId)));

            Assert.Equal(activeAfterRecovery, fx.ActiveExeText());
            Assert.Empty(fx.LeftoverWorkDirs());
            Assert.Single(Directory.GetDirectories(fx.Root, "app-*"), dir => dir.EndsWith(activeAfterRecovery.Substring(1), StringComparison.Ordinal));
        }

        [Fact]
        public void PowerLossAfterMovingAStrayFolderAsideRestoresIt()
        {
            using var fx = new Fixture();
            Directory.CreateDirectory(Path.Combine(fx.Root, "app-1.1.0"));
            File.WriteAllText(Path.Combine(fx.Root, "app-1.1.0", "partial.dll"), "stray");
            var swap = new PortableSwapService(fx.Store)
            {
                AfterStep = phase => { if (phase == PortableSwapPhase.OldRenamed) throw new SimulatedPowerLoss(); },
            };
            var (package, manifest) = fx.Package("1.1.0");
            PortableSwapJournal journal = fx.Begin(swap, manifest);

            Assert.Throws<SimulatedPowerLoss>(() => swap.Apply(journal, package, manifest, fx.PublicKey));
            Assert.Empty(fx.Startup()!);

            Assert.True(File.Exists(Path.Combine(fx.Root, "app-1.1.0", "partial.dll")));
            Assert.Equal("v1.0.0", fx.ActiveExeText());
            Assert.Empty(fx.LeftoverWorkDirs());
        }

        [Fact]
        public void TamperedOrForeignJournalIsTreatedAsMissingEvidence()
        {
            using var fx = new Fixture();
            var swap = new PortableSwapService(fx.Store);
            var (_, manifest) = fx.Package("1.1.0");
            PortableSwapJournal journal = fx.Begin(swap, manifest);
            string path = Path.Combine(swap.RunDirectory(journal.RunId), "journal.json");

            Assert.Null(swap.LoadJournal(journal.RunId, Path.Combine(fx.Root, "..", "Other")));
            File.WriteAllText(path, File.ReadAllText(path).Replace("\"completed_phase\": \"none\"", "\"completed_phase\": \"new_moved\""));
            File.Delete(path + ".bak");

            Assert.Null(swap.LoadJournal(journal.RunId, fx.Root));
            Assert.Empty(swap.FindRuns(fx.Root));
        }

        [Fact]
        public void LauncherFallsBackToPreviousWhenCurrentFolderIsIncomplete()
        {
            using var fx = new Fixture();
            var swap = new PortableSwapService(fx.Store);
            var (package, manifest) = fx.Package("1.1.0");
            swap.Apply(fx.Begin(swap, manifest), package, manifest, fx.PublicKey);

            File.Delete(Path.Combine(fx.Root, "app-1.1.0", PortableLayout.AppExeName));
            Assert.Equal("v1.0.0", fx.ActiveExeText());

            File.Delete(Path.Combine(fx.Root, "app-1.0.0", PortableLayout.AppExeName));
            Assert.Null(PortableLayout.ResolveAppDirectory(fx.Root));
        }

        [Fact]
        public void FlatInstallGetsLauncherAndPointerOnFirstSwap()
        {
            using var fx = new Fixture(launcherLayout: false);
            var swap = new PortableSwapService(fx.Store);
            var (package, manifest) = fx.Package("1.1.0");

            Assert.Equal(PortableSwapPhase.Done, swap.Apply(fx.Begin(swap, manifest), package, manifest, fx.PublicKey));

            Assert.Equal("launcher-1.1.0", File.ReadAllText(Path.Combine(fx.Root, PortableLayout.LauncherFileName)));
            Assert.Null(PortableLayout.ReadCurrent(fx.Root)!.Previous);
            Assert.Equal("v1.1.0", fx.ActiveExeText());
        }

        [Fact]
        public void StartupFinishesARunCutAfterTheNewFolderMovedInButBeforeThatStepWasWritten()
        {
            using var fx = new Fixture();
            fx.AddVersionFolder("app-1.1.0");
            var swap = new PortableSwapService(fx.Store)
            {
                AfterStep = phase => { if (phase == PortableSwapPhase.OldRenamed) throw new SimulatedPowerLoss(); },
            };
            var (package, manifest) = fx.Package("1.1.0");
            PortableSwapJournal journal = fx.Begin(swap, manifest);
            Assert.Throws<SimulatedPowerLoss>(() => swap.Apply(journal, package, manifest, fx.PublicKey));
            Directory.Move(journal.StagedDir, Path.Combine(fx.Root, "app-1.1.0"));

            Assert.Empty(fx.Startup()!);

            Assert.Equal("v1.1.0", fx.ActiveExeText());
            Assert.Equal("app-1.0.0", PortableLayout.ReadCurrent(fx.Root)!.Previous);
            Assert.Empty(fx.LeftoverWorkDirs());
        }

        [Theory]
        [InlineData(FileShare.Read, PortableSwapPhase.Staged, "v1.0.0")]
        [InlineData(FileShare.None, PortableSwapPhase.Staged, "v1.0.0")]
        [InlineData(FileShare.Read, PortableSwapPhase.NewMoved, "v1.1.0")]
        [InlineData(FileShare.None, PortableSwapPhase.NewMoved, "v1.1.0")]
        public void StartupLeavesARunWhoseJournalAnotherProgramHoldsAndFinishesItNextTime(FileShare share, PortableSwapPhase lossAfter, string active)
        {
            using var fx = new Fixture();
            var swap = new PortableSwapService(fx.Store) { AfterStep = phase => { if (phase == lossAfter) throw new SimulatedPowerLoss(); } };
            var (package, manifest) = fx.Package("1.1.0");
            PortableSwapJournal journal = fx.Begin(swap, manifest);
            Assert.Throws<SimulatedPowerLoss>(() => swap.Apply(journal, package, manifest, fx.PublicKey));

            using (new FileStream(Path.Combine(swap.RunDirectory(journal.RunId), "journal.json"), FileMode.Open, FileAccess.Read, share))
            {
                Assert.Empty(fx.Startup()!);
            }

            Assert.Empty(Directory.GetFiles(swap.RunDirectory(journal.RunId), "*.corrupt-*"));
            Assert.Equal(lossAfter, swap.LoadJournal(journal.RunId, fx.Root)!.CompletedPhase);
            Assert.Empty(fx.Startup()!);
            Assert.False(Directory.Exists(swap.RunDirectory(journal.RunId)));
            Assert.Equal(active, fx.ActiveExeText());
        }

        [Theory]
        [InlineData(FileShare.Read, PortableSwapPhase.NewMoved, "v1.1.0")]
        [InlineData(FileShare.None, PortableSwapPhase.NewMoved, "v1.1.0")]
        [InlineData(FileShare.Read, PortableSwapPhase.None, "v1.0.0")]
        [InlineData(FileShare.None, PortableSwapPhase.None, "v1.0.0")]
        public async Task JournalHeldDuringTheSwapRestartsWithoutAMessageAndStartupFinishes(FileShare share, PortableSwapPhase heldAfter, string active)
        {
            using var fx = new Fixture();
            FileStream? held = null;
            string runId = string.Empty;
            var swap = new PortableSwapService(fx.Store);
            void Hold() => held = new FileStream(Path.Combine(swap.RunDirectory(runId), "journal.json"), FileMode.Open, FileAccess.Read, share);
            swap.AfterStep = phase => { if (phase == heldAfter) Hold(); };
            var (_, manifest) = fx.Package("1.1.0");
            PortableSwapJournal journal = fx.Begin(swap, manifest);
            runId = journal.RunId;
            swap.SaveManifest(runId, manifest);
            int code;
            try
            {
                code = await PortableUpdateHandoffTests.RunReplacerAsync(journal, (id, target) =>
                {
                    if (heldAfter == PortableSwapPhase.None)
                    {
                        Hold();
                    }
                    return swap.ApplyRun(id, target, fx.PublicKey);
                });
                Assert.False(PortableUpdateHandoff.IsUpdateLockHeld(fx.Root));
            }
            finally
            {
                held?.Dispose();
            }

            Assert.Equal((null, true), PortableUpdateHandoff.AfterReplace(code, parentExited: true));
            Assert.Empty(fx.Startup()!);
            Assert.Equal(active, fx.ActiveExeText());
            Assert.False(Directory.Exists(swap.RunDirectory(runId)));
        }

        [Fact]
        public void OnlyARealInterventionStopsTheReplacerWithAMessage()
        {
            Assert.Equal((LocalizationKeys.UpdateNeedsIntervention, false), PortableUpdateHandoff.AfterReplace(PortableUpdateHandoff.ExitNeedsIntervention, true));
            Assert.Equal((LocalizationKeys.UpdateNotApplied, true), PortableUpdateHandoff.AfterReplace(PortableUpdateHandoff.ExitSwapFailed, true));
            Assert.Equal((null, false), PortableUpdateHandoff.AfterReplace(PortableUpdateHandoff.ExitNoCommit, false));
        }

        [Fact]
        public void StartupReportsARunItCannotFinishAndKeepsItsFolder()
        {
            using var fx = new Fixture();
            var swap = new PortableSwapService(fx.Store) { AfterStep = phase => { if (phase == PortableSwapPhase.NewMoved) throw new SimulatedPowerLoss(); } };
            var (package, manifest) = fx.Package("1.1.0");
            PortableSwapJournal journal = fx.Begin(swap, manifest);
            Assert.Throws<SimulatedPowerLoss>(() => swap.Apply(journal, package, manifest, fx.PublicKey));
            File.WriteAllText(Path.Combine(fx.Root, "app-1.1.0", "vi", "PrintWork.Desktop.resources.dll"), "damaged");

            PortableSwapJournal reported = Assert.Single(fx.Startup()!);

            Assert.Equal(journal.RunId, reported.RunId);
            Assert.Equal(PortableSwapPhase.NeedsIntervention, swap.LoadJournal(journal.RunId, fx.Root)!.CompletedPhase);
            Assert.True(Directory.Exists(swap.RunDirectory(journal.RunId)));
            Assert.Equal("v1.0.0", fx.ActiveExeText());
            Assert.Empty(fx.Startup()!); // reported once, when it turned needs_intervention
        }

        [Fact]
        public void StartupLeavesAPreparedRunToALiveSessionAndNeverRecoversUnderAHeldLock()
        {
            using var fx = new Fixture();
            var swap = new PortableSwapService(fx.Store);
            var (_, manifest) = fx.Package("1.1.0");
            PortableSwapJournal journal = fx.Begin(swap, manifest);

            Assert.Empty(fx.Startup(otherSessionAlive: true)!);
            Assert.Equal(PortableSwapPhase.None, swap.LoadJournal(journal.RunId, fx.Root)!.CompletedPhase);

            using var held = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            var holder = new Thread(() =>
            {
                using var m = new Mutex(true, PortableSwapService.UpdateLockName(fx.Root));
                held.Set();
                release.Wait();
                m.ReleaseMutex();
            });
            holder.Start();
            held.Wait();
            try
            {
                Assert.Null(fx.Startup());
            }
            finally
            {
                release.Set();
                holder.Join();
            }

            Assert.Empty(fx.Startup()!);
            Assert.False(Directory.Exists(swap.RunDirectory(journal.RunId)));
        }

        [Fact]
        public void FlatInstallFromTheReleaseLayoutSwapsToAWorkingLauncherLayout()
        {
            using var fx = new Fixture(launcherLayout: false);
            // The real Desktop build output, staged as release.yml does: top files without .pdb/.xml, plus subfolders.
            string testOut = AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\');
            string config = Path.GetFileName(Path.GetDirectoryName(testOut))!;
            string desktopOut = Path.GetFullPath(Path.Combine(testOut, "..", "..", "..", "..", "..", "src", "PrintWork.Desktop", "bin", config, "net48"));
            string stage = Path.Combine(fx.Temp, "stage");
            foreach (string file in Directory.GetFiles(desktopOut).Where(f => Path.GetExtension(f) is not ".pdb" and not ".xml"))
            {
                Directory.CreateDirectory(stage);
                File.Copy(file, Path.Combine(stage, Path.GetFileName(file)));
            }
            foreach (string dir in Directory.GetDirectories(desktopOut, "*", SearchOption.AllDirectories))
            {
                Directory.CreateDirectory(Path.Combine(stage, dir.Substring(desktopOut.Length + 1)));
            }
            foreach (string file in Directory.GetFiles(desktopOut, "*", SearchOption.AllDirectories).Where(f => Path.GetDirectoryName(f) != desktopOut))
            {
                File.Copy(file, Path.Combine(stage, file.Substring(desktopOut.Length + 1)));
            }
            foreach (string file in Directory.GetFiles(stage))
            {
                File.Copy(file, Path.Combine(fx.Root, Path.GetFileName(file)), overwrite: true);
            }
            Assert.True(File.Exists(Path.Combine(stage, PortableLayout.LauncherFileName)), "the package must carry the fixed launcher");
            var swap = new PortableSwapService(fx.Store);
            var (package, manifest) = fx.PackageFromDirectory(stage, "1.1.0");

            Assert.Equal(PortableSwapPhase.Done, swap.Apply(fx.Begin(swap, manifest), package, manifest, fx.PublicKey));

            string newExe = Path.Combine(fx.Root, "app-1.1.0", PortableLayout.AppExeName);
            Assert.Equal(File.ReadAllBytes(Path.Combine(stage, PortableLayout.LauncherFileName)),
                File.ReadAllBytes(Path.Combine(fx.Root, PortableLayout.LauncherFileName)));
            Assert.Equal(newExe, LauncherTarget.Resolve(fx.Root, fx.Store.BaseDirectory));
            // The old flat Desktop the user's shortcut still starts hands off; the new one runs.
            Assert.Equal(newExe, PortableUpdateHandoff.ActiveVersionElsewhere(fx.Root, fx.Root));
            Assert.Null(PortableUpdateHandoff.ActiveVersionElsewhere(fx.Root, Path.Combine(fx.Root, "app-1.1.0")));
        }

        [Fact]
        public void DataFolderInsideTheTargetOrJunctionedIntoItIsRefused()
        {
            using var fx = new Fixture();
            Assert.True(new PortableSwapService(fx.Store).IsSafeTarget(fx.Root));
            Assert.False(new PortableSwapService(new LocalConfigStore(Path.Combine(fx.Root, "data"))).IsSafeTarget(fx.Root));

            string inner = Path.Combine(fx.Root, "inner");
            string link = Path.Combine(fx.Temp, "linked-data");
            Directory.CreateDirectory(inner);
            using (Process mklink = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{inner}\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
            })!)
            {
                mklink.WaitForExit();
            }
            Assert.True(Directory.Exists(link));
            var junctioned = new PortableSwapService(new LocalConfigStore(link));
            Assert.False(junctioned.IsSafeTarget(fx.Root));

            var (package, manifest) = fx.Package("1.1.0");
            Assert.Equal(PortableSwapPhase.RolledBack, junctioned.Apply(fx.Begin(junctioned, manifest), package, manifest, fx.PublicKey));
            Assert.Equal("v1.0.0", fx.ActiveExeText());
            Directory.Delete(link);
        }

        [Theory]
        [InlineData(PortableSwapPhase.None)]
        [InlineData(PortableSwapPhase.Done)]
        public void StartupFromARecoveryFolderKeepsEveryFileOfItsOwnRun(PortableSwapPhase running)
        {
            using var fx = new Fixture();
            var swap = new PortableSwapService(fx.Store);
            var (package, manifest) = fx.Package("1.1.0");
            var runs = new Dictionary<PortableSwapPhase, PortableSwapJournal>
            {
                [PortableSwapPhase.Done] = fx.Begin(swap, manifest),
                [PortableSwapPhase.None] = fx.Begin(swap, manifest),
            };
            foreach (PortableSwapJournal run in runs.Values)
            {
                Assert.NotNull(swap.PrepareRecoveryCopy(run, Path.Combine(fx.Root, "app-1.0.0")));
            }
            Assert.Equal(PortableSwapPhase.Done, swap.Apply(runs[PortableSwapPhase.Done], package, manifest, fx.PublicKey));
            string own = runs[running].RunId;
            string[] before = Directory.GetFiles(swap.RunDirectory(own), "*", SearchOption.AllDirectories);

            Assert.Empty(fx.Startup(appDir: swap.RecoveryDirectory(own))!);

            Assert.All(before, file => Assert.True(File.Exists(file), file));
            Assert.Equal(fx.Root, new PortableSwapService(fx.Store).LoadRecoveryJournal(swap.RecoveryDirectory(own))!.TargetDir);
            Assert.Equal(swap.RunDirectory(own), Assert.Single(Directory.GetDirectories(fx.Store.UpdatesDirectory)));
        }

        [Fact]
        public void StartupKeepsAFinishedRunWhileAnotherSessionMayRunFromItsRecoveryCopy()
        {
            using var fx = new Fixture();
            var swap = new PortableSwapService(fx.Store);
            var (package, manifest) = fx.Package("1.1.0");
            PortableSwapJournal journal = fx.Begin(swap, manifest);
            string recovery = swap.PrepareRecoveryCopy(journal, Path.Combine(fx.Root, "app-1.0.0"))!;
            Assert.Equal(PortableSwapPhase.Done, swap.Apply(journal, package, manifest, fx.PublicKey));

            Assert.Empty(fx.Startup(otherSessionAlive: true, appDir: fx.Root)!);
            Assert.True(File.Exists(Path.Combine(recovery, PortableLayout.AppExeName)));

            Assert.Empty(fx.Startup(otherSessionAlive: false, appDir: fx.Root)!);
            Assert.False(Directory.Exists(swap.RunDirectory(journal.RunId)));
        }

        [Theory]
        [InlineData("recovery\\" + PortableLayout.AppExeName)]
        [InlineData("package.zip")]
        public void CleanupBlockedByALockedFileIsFinishedByTheNextOne(string locked)
        {
            using var fx = new Fixture();
            var swap = new PortableSwapService(fx.Store);
            var (package, manifest) = fx.Package("1.1.0");
            PortableSwapJournal journal = fx.Begin(swap, manifest);
            Assert.NotNull(swap.PrepareRecoveryCopy(journal, Path.Combine(fx.Root, "app-1.0.0")));
            Assert.Equal(PortableSwapPhase.Done, swap.Apply(journal, package, manifest, fx.PublicKey));

            using (new FileStream(Path.Combine(swap.RunDirectory(journal.RunId), locked), FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                swap.CleanupFinishedRuns(fx.Root);
                Assert.True(Directory.Exists(swap.RunDirectory(journal.RunId)));
            }

            swap.CleanupFinishedRuns(fx.Root);
            Assert.False(Directory.Exists(swap.RunDirectory(journal.RunId)));
        }

        [Fact]
        public void RecoveryCopyServesOnlyTheRootInItsVerifiedJournal()
        {
            using var fx = new Fixture();
            var swap = new PortableSwapService(fx.Store);
            var (_, manifest) = fx.Package("1.1.0");
            PortableSwapJournal journal = fx.Begin(swap, manifest);
            string recovery = swap.PrepareRecoveryCopy(journal, Path.Combine(fx.Root, "app-1.0.0"))!;
            var fromRecovery = new PortableSwapService(fx.Store, recovery);

            Assert.Equal(journal.RunId, swap.LoadRecoveryJournal(recovery + "\\")!.RunId);
            Assert.Equal(fx.Root, swap.InstallRootOf(recovery));
            Assert.Null(swap.LoadRecoveryJournal(swap.RunDirectory(journal.RunId)));
            Assert.Null(swap.LoadRecoveryJournal(Path.Combine(fx.Temp, journal.RunId, "recovery")));
            Assert.Null(swap.LoadRecoveryJournal(Path.Combine(fx.Root, "app-1.0.0")));

            // The install lost its pointer and Desktop: only this recovery copy may still update it.
            File.Delete(Path.Combine(fx.Root, PortableLayout.CurrentFileName));
            string stranger = Path.Combine(fx.Temp, "documents");
            Directory.CreateDirectory(stranger);
            Assert.True(fromRecovery.IsSafeTarget(fx.Root));
            Assert.False(fromRecovery.IsSafeTarget(stranger));
            Assert.False(fromRecovery.IsSafeTarget(recovery));
            Assert.False(swap.IsSafeTarget(fx.Root));

            string path = Path.Combine(swap.RunDirectory(journal.RunId), "journal.json");
            string escaped = fx.Root.Replace("\\", "\\\\");
            File.WriteAllText(path, File.ReadAllText(path).Replace(escaped, stranger.Replace("\\", "\\\\")));
            File.Delete(path + ".bak");
            Assert.Null(swap.LoadRecoveryJournal(recovery));
            Assert.False(fromRecovery.IsSafeTarget(stranger));
        }

        [Fact]
        public void RootWithoutAPrintWorkMarkerIsRefused()
        {
            using var fx = new Fixture(launcherLayout: false);
            File.Delete(Path.Combine(fx.Root, PortableLayout.AppExeName));
            Assert.False(new PortableSwapService(fx.Store).IsSafeTarget(fx.Root));
        }

        [Fact]
        public void RecoveryCopyTakesOnlyTheRunningAppFiles()
        {
            using var fx = new Fixture(launcherLayout: false);
            File.WriteAllText(Path.Combine(fx.Root, "PrintWork.Core.dll"), "core");
            File.WriteAllText(Path.Combine(fx.Root, "PrintWork.Desktop.exe.config"), "cfg");
            File.WriteAllText(Path.Combine(fx.Root, "notes.txt"), "user");
            Directory.CreateDirectory(Path.Combine(fx.Root, "runtimes", "win-x64", "native"));
            File.WriteAllText(Path.Combine(fx.Root, "runtimes", "win-x64", "native", "WebView2Loader.dll"), "native");
            Directory.CreateDirectory(Path.Combine(fx.Root, "app-data"));
            File.WriteAllText(Path.Combine(fx.Root, "app-data", "plan.txt"), "user");
            fx.AddVersionFolder("app-0.9.0");
            var swap = new PortableSwapService(fx.Store);
            var (_, manifest) = fx.Package("1.1.0");

            string recovery = swap.PrepareRecoveryCopy(fx.Begin(swap, manifest), fx.Root)!;

            Assert.Equal(new[] { "PrintWork.Core.dll", "PrintWork.Desktop.exe", "PrintWork.Desktop.exe.config", @"runtimes\win-x64\native\WebView2Loader.dll" },
                Directory.GetFiles(recovery, "*", SearchOption.AllDirectories).Select(f => f.Substring(recovery.Length + 1)).OrderBy(f => f, StringComparer.Ordinal));
        }

        [Fact]
        public void SwitchRetiresOnlyTheVersionLeavingHistoryAndKeepsUserAndBusyFolders()
        {
            using var fx = new Fixture();
            fx.AddVersionFolder("app-0.9.0");
            fx.AddVersionFolder("app-0.8.0");
            Directory.CreateDirectory(Path.Combine(fx.Root, "app-data"));
            File.WriteAllText(Path.Combine(fx.Root, PortableLayout.CurrentFileName), "{\"format_version\":1,\"current\":\"app-1.0.0\",\"previous\":\"app-0.9.0\"}");
            var swap = new PortableSwapService(fx.Store);
            var (package, manifest) = fx.Package("1.1.0");

            Assert.Equal(PortableSwapPhase.Done, swap.Apply(fx.Begin(swap, manifest), package, manifest, fx.PublicKey));

            Assert.False(Directory.Exists(Path.Combine(fx.Root, "app-0.9.0")));
            Assert.True(Directory.Exists(Path.Combine(fx.Root, "app-0.8.0")));
            Assert.True(Directory.Exists(Path.Combine(fx.Root, "app-data")));
            Assert.Empty(fx.LeftoverWorkDirs());

            // Another session still runs app-1.0.0 when it leaves history: its folder stays.
            var (package2, manifest2) = fx.Package("1.2.0");
            using (new FileStream(Path.Combine(fx.Root, "app-1.0.0", PortableLayout.AppExeName), FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                Assert.Equal(PortableSwapPhase.Done, swap.Apply(fx.Begin(swap, manifest2), package2, manifest2, fx.PublicKey));
            }
            Assert.Equal("v1.0.0", File.ReadAllText(Path.Combine(fx.Root, "app-1.0.0", PortableLayout.AppExeName)));
            Assert.Equal("app-1.1.0", PortableLayout.ReadCurrent(fx.Root)!.Previous);
            Assert.Empty(fx.LeftoverWorkDirs());
        }

        [Fact]
        public void ExtractedFilesThatDifferFromThePackageNeverBecomeCurrent()
        {
            using var fx = new Fixture();
            var swap = new PortableSwapService(fx.Store)
            {
                AfterStep = phase =>
                {
                    if (phase == PortableSwapPhase.NewMoved)
                    {
                        File.WriteAllText(Path.Combine(fx.Root, "app-1.1.0", PortableLayout.AppExeName), "swapped");
                    }
                },
            };
            var (package, manifest) = fx.Package("1.1.0");

            Assert.Equal(PortableSwapPhase.RolledBack, swap.Apply(fx.Begin(swap, manifest), package, manifest, fx.PublicKey));

            Assert.Equal("app-1.0.0", PortableLayout.ReadCurrent(fx.Root)!.Current);
            Assert.False(Directory.Exists(Path.Combine(fx.Root, "app-1.1.0")));
            Assert.Empty(fx.LeftoverWorkDirs());
        }

        [Fact]
        public void UpdateLockNameDependsOnlyOnTheNormalizedTarget()
        {
            string name = PortableSwapService.UpdateLockName(@"C:\Apps\PrintWork");
            Assert.Equal(name, PortableSwapService.UpdateLockName(@"c:\apps\printwork\"));
            Assert.NotEqual(name, PortableSwapService.UpdateLockName(@"C:\Apps\PrintWork2"));
            Assert.Matches(@"^Local\\PrintWorkUpdate_[0-9A-F]{16}$", name);
            Assert.Equal(TimeSpan.FromSeconds(15), PortableSwapService.HandoffTimeout);
            Assert.Equal(TimeSpan.FromSeconds(15), PortableSwapService.ParentExitTimeout);
        }
    }
}
