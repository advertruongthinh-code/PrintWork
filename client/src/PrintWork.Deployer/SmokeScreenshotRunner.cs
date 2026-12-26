using System;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using PrintWork.Core.Services;
using PrintWork.Deployer.Core.Contracts;
using PrintWork.Deployer.Core.Services;
using PrintWork.Deployer.Core.ViewModels;
using PrintWork.Deployer.Remote.Nas;
using PrintWork.Deployer.Resources;
using PrintWork.Deployer.Themes;
using PrintWork.Deployer.Views;

namespace PrintWork.Deployer
{
    public static class SmokeScreenshotRunner
    {
        private static readonly string[] Screens =
        {
            "w1", "w2", "w3", "w4", "advanced", "data", "danger-dialog", "hostkey-dialog", "acl-dialog",
            "data-down", "resolve-resume", "resolve-keep", "resolve-return", "resolve-return-instead", "resolve-retry", "resolve-nothing", "resolve-state-lost",
        };

        public static int ScreenCount => Screens.Length;

        public static int Run(string output)
        {
            try
            {
                Directory.CreateDirectory(output);
                Application.Current.ShutdownMode = ShutdownMode.OnExplicitShutdown;
                foreach (bool dark in new[] { false, true })
                {
                    DeployerThemeManager.Apply(dark ? ThemeMode.Dark : ThemeMode.Light);
                    string suffix = dark ? "dark" : "light";
                    for (int i = 0; i < Screens.Length; i++)
                    {
                        using var session = MakeFixture();
                        Window window = MakeWindow(session, i);
                        Capture(window, Path.Combine(output, "deployer-" + Screens[i] + "-" + suffix + ".png"));
                    }
                }

                return 0;
            }
            catch (Exception ex)
            {
                File.WriteAllText(Path.Combine(output, "deployer-smoke-error.txt"), ex.ToString());
                return 1;
            }
        }

        public static DeployerSession MakeFixture()
        {
            string isolated = Path.Combine(Path.GetTempPath(), "PrintWork.Deployer.Smoke", Guid.NewGuid().ToString("N"));
            var session = new DeployerSession(isolated, () => null);
            session.Connect.Host = "nas-office.example.test";
            session.Connect.Username = "printwork-admin";
            session.Package.Versions.Add(new ReleaseInfo("1.1.0", false, DateTime.UtcNow));
            session.Package.SelectedVersion = session.Package.Versions[0];
            session.Package.Mode = VersionPolicy.DecideMode(true, true, false);
            session.Roles.Entries.Add(new RoleMappingEntry("S-1-5-21-1-2-3-1001", MappingEntryKind.Group,
                PrintWorkRole.Manager, "Administration Dept."));
            session.Roles.Entries.Add(new RoleMappingEntry("S-1-5-21-1-2-3-1002", MappingEntryKind.Group,
                PrintWorkRole.Coordinator, "Office Dept."));
            session.Roles.CanaryUsername = "printwork-qa";
            var officeGroup = new DirectoryChoice("Office Dept.", "S-1-5-21-1-2-3-1002", "CN=Office Dept.,DC=example,DC=test", MappingEntryKind.Group);
            session.DirectoryMatches.Add(officeGroup);
            session.DesignGroups.Add(new DirectoryChoice(LocExtension.Get("NoDesignGroup"), string.Empty, string.Empty, MappingEntryKind.Group));
            session.DesignGroup = session.DesignGroups[0];
            session.PermissionRows.Add(LocExtension.Get("PermissionPending"));
            session.PermissionRows.Add(LocExtension.Get("WorkshopRightsNotChecked"));
            session.SetPermissionWarnings(true);
            session.Review.Summary.Add(LocExtension.Format("SelectedNas", "nas-office.example.test"));
            session.Review.Summary.Add(LocExtension.Format("SelectedRelease", "1.1.0"));
            session.Review.Summary.Add(LocExtension.Format("SelectedCanary", "printwork-qa"));
            session.Review.Summary.Add(LocExtension.Format("SelectedRoles", 2));
            session.Review.Log.Add("P1");
            session.Review.Log.Add("P2");
            session.Advanced.IsUpgrade = true;
            session.OfficeUrl = "https://printwork.example.test/";
            session.Advanced.OfficeLanCidrsText = "192.0.2.0/24";
            var backup = new BackupDescriptor("1.0.0", 6, "ead33db8-d1f7-4cd7-aa45-199dd5e9f6aa",
                DateTime.UtcNow, "fixture", BackupReason.Manual, new string('0', 64), 65536, "ok", new string('0', 64));
            var captured = new DateTime(2026, 11, 29, 11, 0, 0, DateTimeKind.Utc);
            session.Data.Backups.Add(new BackupEntry(BackupCatalog.BuildName("1.0.0", 6, captured), 65536,
                captured, backup, BackupStatus.Verified));
            return session;
        }

        public static Window MakeWindow(DeployerSession session, int screen)
        {
            if (screen == 6)
            {
                var model = new DangerConfirmViewModel(_ => true, DeleteConfirmation.Dialog | DeleteConfirmation.TypeNasName,
                    "nas-office.example.test", false);
                return new DangerConfirmDialog(model, LocExtension.Format("UninstallDetails", 2, 3));
            }

            if (screen == 7)
            {
                return new HostKeyDialog(new HostKeyViewModel("nas-office.example.test:22",
                    "SHA256:ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopq", null));
            }

            if (screen == 8)
            {
                return DeployerSession.MakeAclConfirmWindow("AclApply", LocExtension.Format("AclApplyHint", "/volume1/XuatFile"),
                    new[] { LocExtension.Format("AclPreviewRow", "r-x---a-R-c--", "group:EXAMPLE\\Design:allow:rwxpdDaARWc--:fd--") });
            }

            if (screen >= 10)
            {
                return MakeResolveDialog(Screens[screen]);
            }

            if (screen == 9)
            {
                string invalid = LocExtension.Get("RightsFileInvalid");
                session.PendingRunWarning = LocExtension.Format("PendingRunDown", "1.1.0", "nas-office.example.test") + " " + invalid;
                session.DataFeedback = invalid + " " + LocExtension.Get("RightsFileRepair");
                session.RepairCommand = "sudo install -T -m 0640 -o 1026 -g 100 /volume1/docker/printwork/deploy-state/20261225T140000Z/role-mapping.json /volume1/docker/printwork/data/role-mapping.json";
                screen = 5;
            }
            else if (screen == 5)
            {
                session.PendingRunWarning = LocExtension.Format("PendingRun", "1.1.0", "nas-office.example.test") + " " +
                    LocExtension.Format("PendingRunRights", LocExtension.Format("RightsDifference", "Office Dept.",
                        LocExtension.Get("Coordinator"), LocExtension.Get("Manager")));
            }

            var window = new MainWindow(session);
            window.Preview(screen);
            return window;
        }

        // One dialog for every way an unfinished run is closed, with the longest list of facts that way can have.
        private static Window MakeResolveDialog(string screen)
        {
            if (screen == "resolve-state-lost")
            {
                return DeployerSession.MakeAclConfirmWindow("ResolveRun", LocExtension.Get("ResolveRun_StateLost"),
                    new[] { "/volume1/Setup/PrintWork/deploy-state/journal-0123456789abcdef0123456789abcdef.json" });
            }

            bool first = screen == "resolve-nothing";
            bool started = screen != "resolve-resume";
            var run = new DeploymentJournalRecord("0123456789abcdef0123456789abcdef", first ? "Bootstrap" : "Upgrade", "ead33db8-d1f7-4cd7-aa45-199dd5e9f6aa",
                first ? null : "1.0.0", "1.1.0", new string('a', 64), "NeedsManualRecovery", started ? "P6" : "P4", started, first ? null : (int?)7, 8, true,
                first ? null : "printwork-db-1.0.0-s7-20261225T130000Z.sqlite", first ? null : "20261225T130000Z", null, null, 3, "2026-12-25T13:05:00Z",
                failure: started ? "CanaryFailed: the canary login failed: ad_unavailable" : "StepFailed: docker load failed (exit 1)",
                keptDatabase: screen == "resolve-retry" ? "printwork-db-1.1.0-s8-20261225T140000Z.sqlite" : null);
            bool instead = screen == "resolve-return-instead";
            var seen = new RunInspection(new string('b', 64), false, new[]
            {
                new RoleMappingDifference("Office Dept.", PrintWorkRole.Coordinator, PrintWorkRole.Manager),
                new RoleMappingDifference("Design Dept.", PrintWorkRole.Operator, null),
            })
            {
                Way = screen switch
                {
                    "resolve-resume" => RunResolution.ResumePrevious,
                    "resolve-keep" => RunResolution.KeepNewVersion,
                    "resolve-return" or "resolve-return-instead" => RunResolution.ReturnToPrevious,
                    "resolve-retry" => RunResolution.RetryInstall,
                    _ => RunResolution.NothingInstalled,
                },
                ConfigurationLost = !started,
                LoginCode = instead || screen == "resolve-keep" ? "ad_unavailable" : null,
                Alternative = screen == "resolve-keep" ? RunResolution.ReturnToPrevious : null,
            };
            return DeployerSession.MakeAclConfirmWindow("ResolveRun", LocExtension.Format("ResolveRun_" + (instead ? "ReturnInstead" : seen.Way.ToString()), run.PreviousVersion ?? string.Empty, run.TargetVersion),
                DeployerSession.DescribeRun(run, seen, string.Empty).ToArray());
        }

        private static void Capture(Window window, string path)
        {
            window.ShowInTaskbar = false;
            try
            {
                window.Show();
                window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                window.UpdateLayout();
                var bitmap = new RenderTargetBitmap((int)Math.Ceiling(window.ActualWidth), (int)Math.Ceiling(window.ActualHeight),
                    96, 96, PixelFormats.Pbgra32);
                bitmap.Render(window);
                var png = new PngBitmapEncoder();
                png.Frames.Add(BitmapFrame.Create(bitmap));
                using var stream = File.Create(path);
                png.Save(stream);
            }
            finally
            {
                window.Close();
            }
        }
    }
}
