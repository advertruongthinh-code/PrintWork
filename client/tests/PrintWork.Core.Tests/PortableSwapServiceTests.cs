using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using PrintWork.Core.Contracts;
using PrintWork.Core.Services;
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

            public PortableSwapJournal Begin(PortableSwapService swap, ReleaseManifestResponse manifest)
                => swap.BeginRun(Root, new PortablePackageInfo { Version = "1.0.0" },
                    new PortablePackageInfo { Version = manifest.LatestVersion, Sha256 = manifest.Sha256 });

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
            File.Copy(package, swap.PackagePath(journal.RunId));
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
        [InlineData(PortableSwapPhase.Staged, PortableSwapPhase.RolledBack, "v1.0.0")]
        [InlineData(PortableSwapPhase.NewMoved, PortableSwapPhase.Done, "v1.1.0")]
        [InlineData(PortableSwapPhase.Verified, PortableSwapPhase.Done, "v1.1.0")]
        public void PowerLossAfterEachStepLeavesARunnableVersionAndRecoveryIsIdempotent(
            PortableSwapPhase lossAfter, PortableSwapPhase recovered, string activeAfterRecovery)
        {
            using var fx = new Fixture();
            var swap = new PortableSwapService(fx.Store) { AfterStep = phase => { if (phase == lossAfter) throw new SimulatedPowerLoss(); } };
            var (package, manifest) = fx.Package("1.1.0");
            PortableSwapJournal journal = fx.Begin(swap, manifest);

            Assert.Throws<SimulatedPowerLoss>(() => swap.Apply(journal, package, manifest, fx.PublicKey));
            Assert.NotNull(fx.ActiveExeText());

            var restarted = new PortableSwapService(fx.Store);
            PortableSwapJournal reloaded = Assert.Single(restarted.FindRuns(fx.Root));
            Assert.Equal(lossAfter, reloaded.CompletedPhase);
            Assert.Equal(recovered, restarted.Recover(reloaded));
            Assert.Equal(recovered, restarted.Recover(restarted.LoadJournal(journal.RunId, fx.Root)!));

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
            Assert.Equal(PortableSwapPhase.RolledBack, new PortableSwapService(fx.Store).Recover(swap.LoadJournal(journal.RunId, fx.Root)!));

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
