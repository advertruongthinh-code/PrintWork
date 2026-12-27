using System;
using System.IO;
using System.Linq;
using PrintWork.Core.Services;
using Xunit;

namespace PrintWork.Core.Tests
{
    // The environment variable is process-wide, so these tests must not run in parallel with others.
    [CollectionDefinition("PRINTWORK_DATA_DIR", DisableParallelization = true)]
    public sealed class DataDirCollection
    {
    }

    [Collection("PRINTWORK_DATA_DIR")]
    public sealed class LocalConfigStoreDataDirTests
    {
        private static readonly Guid DeploymentA = Guid.Parse("77dd6a1d-342f-4ae7-a534-b27334063f13");
        private static readonly Guid DeploymentB = Guid.Parse("fb96629e-184d-49ab-ac56-52d26d921e54");

        [Fact]
        public void UiLayoutIsSplitPerDeploymentAndAccountIncludingLongSimilarNames()
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path, new Version(10, 0));
            long session = store.BeginUiLayoutSession();
            string longA = new string('a', 80) + "-one";
            string longB = new string('a', 80) + "-two";
            UiLayoutScope a = store.CreateUiLayoutScope(DeploymentA, longA, session, 1);
            UiLayoutScope b = store.CreateUiLayoutScope(DeploymentA, longB, session, 2);
            UiLayoutScope otherDeployment = store.CreateUiLayoutScope(DeploymentB, longA, session, 3);

            Assert.True(a.TrySave(new UiPreferences { FrozenColumnCount = 1 }));
            Assert.True(b.TrySave(new UiPreferences { FrozenColumnCount = 3 }));

            Assert.Equal(1, a.Load().FrozenColumnCount);
            Assert.Equal(3, b.Load().FrozenColumnCount);
            Assert.Equal(2, otherDeployment.Load().FrozenColumnCount);
            Assert.Equal(store.GetUiPrefsPath(DeploymentA, longA.ToUpperInvariant()), a.PrefsPath);
            Assert.Equal(3, new[] { a.PrefsPath, b.PrefsPath, otherDeployment.PrefsPath }.Distinct().Count());
        }

        [Fact]
        public void LegacySharedPreferencesAreImportedOncePerAccount()
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path, new Version(10, 0));
            store.SaveUiPreferences(new UiPreferences { ThemeMode = ThemeMode.Dark, DisplayDimUnit = "cm" });
            long session = store.BeginUiLayoutSession();

            UiLayoutScope first = store.CreateUiLayoutScope(DeploymentA, "in01", session, 1);
            Assert.Equal(ThemeMode.Dark, first.Load().ThemeMode);
            store.SaveUiPreferences(new UiPreferences { ThemeMode = ThemeMode.Light, DisplayDimUnit = "m" });

            Assert.Equal("cm", store.CreateUiLayoutScope(DeploymentA, "IN01", session, 2).Load().DisplayDimUnit);
        }

        [Fact]
        public void Only_theme_and_units_come_from_the_shared_file_and_it_stays_as_it_was()
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path, new Version(10, 0));
            store.SaveUiPreferences(new UiPreferences
            {
                ThemeMode = ThemeMode.Dark, DisplayDimUnit = "cm", DisplayAreaUnit = "cm2", FrozenColumnCount = 1,
                KanbanPinnedOrderIds = { "7" }, RecentPerformers = { new RecentPerformerEntry() }, ColumnWidths = { ["code"] = 99 },
            });
            string shared = Path.Combine(tmp.Path, "ui_prefs.json");
            string before = File.ReadAllText(shared);

            UiPreferences first = store.CreateUiLayoutScope(DeploymentA, "in01", store.BeginUiLayoutSession(), 1).Load();

            Assert.Equal((ThemeMode.Dark, "cm", "cm2"), (first.ThemeMode, first.DisplayDimUnit, first.DisplayAreaUnit));
            Assert.Equal(2, first.FrozenColumnCount);
            Assert.Empty(first.KanbanPinnedOrderIds);
            Assert.Empty(first.RecentPerformers);
            Assert.Empty(first.ColumnWidths);
            Assert.Equal(before, File.ReadAllText(shared));

            File.WriteAllText(shared, "{ broken");
            Assert.Equal("mm", store.CreateUiLayoutScope(DeploymentA, "in02", store.UiLayoutSessionGeneration, 1).Load().DisplayDimUnit);
            Assert.Equal("{ broken", File.ReadAllText(shared));
        }

        [Fact]
        public void A_file_without_the_kinds_of_the_cards_opens_full_cards_and_a_damaged_one_keeps_what_is_right()
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path, new Version(10, 0));
            UiLayoutScope scope = store.CreateUiLayoutScope(DeploymentA, "in01", store.BeginUiLayoutSession(), 1);

            File.WriteAllText(scope.PrefsPath, "{\"kanban_group_by\":\"printer\"}");
            Assert.Equal(("printer", "full", 0), (scope.Load().KanbanGroupBy, scope.Load().KanbanCardMode, scope.Load().KanbanCardModes.Count));

            File.WriteAllText(scope.PrefsPath, "{\"kanban_card_mode\":\"tiny\",\"kanban_card_modes\":[{\"order_id\":7,\"mode\":\"header\"},{\"order_id\":9,\"mode\":\"tiny\"},null," +
                "{\"order_id\":8,\"mode\":\"compact\"},{\"order_id\":7,\"mode\":\"full\"}]}");
            UiPreferences loaded = scope.Load();
            Assert.Equal("full", loaded.KanbanCardMode);
            Assert.Equal(new[] { (8L, "compact"), (7L, "full") }, loaded.KanbanCardModes.Select(m => (m.OrderId, m.Mode!)));

            File.WriteAllText(scope.PrefsPath, "{\"kanban_card_mode\":null,\"kanban_card_modes\":null}");
            Assert.Equal(("full", 0), (scope.Load().KanbanCardMode, scope.Load().KanbanCardModes.Count));
        }

        [Fact]
        public void A_layout_file_of_another_account_is_refused_and_one_without_an_owner_still_loads()
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path, new Version(10, 0));
            long session = store.BeginUiLayoutSession();
            string mine = store.GetUiPrefsPath(DeploymentA, "in01");
            File.WriteAllText(mine, "{\"FrozenColumnCount\":1}"); // as the test builds wrote it
            UiLayoutScope scope = store.CreateUiLayoutScope(DeploymentA, "in01", session, 1);
            Assert.Equal(1, scope.Load().FrozenColumnCount);

            Assert.NotNull(scope.UpdateColumnPreferences(prefs => prefs.FrozenColumnCount = 3));
            Assert.Equal(3, scope.Load().FrozenColumnCount);
            foreach (UiLayoutScope other in new[]
            {
                store.CreateUiLayoutScope(DeploymentA, "in02", session, 1), store.CreateUiLayoutScope(DeploymentB, "in01", session, 1),
            })
            {
                File.Copy(mine, other.PrefsPath);
                Assert.Equal(2, other.Load().FrozenColumnCount);
            }
        }

        [Fact]
        public void StaleWindowSessionOrPreResetSavesAreDropped()
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path, new Version(10, 0));
            long session = store.BeginUiLayoutSession();
            UiLayoutScope window = store.CreateUiLayoutScope(DeploymentA, "in01", session, 1);
            Assert.True(window.TrySave(new UiPreferences { ThemeMode = ThemeMode.Dark, DisplayAreaUnit = "cm2", FrozenColumnCount = 0 }));

            int scheduled = window.ResetCount;
            UiPreferences reset = window.ResetLayoutToDefaults()!;
            Assert.Equal(ThemeMode.Dark, reset.ThemeMode);
            Assert.Equal("cm2", reset.DisplayAreaUnit);
            Assert.Equal(2, reset.FrozenColumnCount);
            Assert.False(window.TrySave(new UiPreferences { FrozenColumnCount = 0 }, scheduled));

            UiLayoutScope closed = store.CreateUiLayoutScope(DeploymentA, "in01", session, 2);
            closed.Close();
            Assert.False(closed.TrySave(new UiPreferences { FrozenColumnCount = 0 }));

            store.BeginUiLayoutSession();
            Assert.False(window.IsCurrent);
            Assert.False(window.TrySave(new UiPreferences { FrozenColumnCount = 0 }));
            Assert.Null(window.UpdateColumnPreferences(prefs => prefs.FrozenColumnCount = 0));
            Assert.Equal(2, store.CreateUiLayoutScope(DeploymentA, "in01", store.UiLayoutSessionGeneration, 3).Load().FrozenColumnCount);
        }

        [Fact]
        public void ResolveBaseDirectory_Prefers_Explicit_Directory()
        {
            Assert.Equal(@"C:\explicit", LocalConfigStore.ResolveBaseDirectory(@"C:\explicit", @"C:\env"));
        }

        [Fact]
        public void ResolveBaseDirectory_Uses_Environment_Value_When_No_Explicit_Directory()
        {
            Assert.Equal(@"C:\env", LocalConfigStore.ResolveBaseDirectory(null, @"  C:\env  "));
            Assert.Equal(@"C:\env", LocalConfigStore.ResolveBaseDirectory("", @"C:\env"));
        }

        [Fact]
        public void ResolveBaseDirectory_Falls_Back_To_LocalAppData_When_Nothing_Is_Set()
        {
            string expected = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "PrintWork");
            Assert.Equal(expected, LocalConfigStore.ResolveBaseDirectory(null, null));
            Assert.Equal(expected, LocalConfigStore.ResolveBaseDirectory(" ", " "));
        }

        [Fact]
        public void ResolveBaseDirectory_Makes_Environment_Path_Absolute()
        {
            string resolved = LocalConfigStore.ResolveBaseDirectory(null, "rel-data");
            Assert.True(Path.IsPathRooted(resolved));
            Assert.Equal(Path.GetFullPath("rel-data"), resolved);
        }

        [Theory]
        [InlineData("bad|path")]
        [InlineData("bad<path>")]
        [InlineData("bad\u0001path")]
        public void ResolveBaseDirectory_Ignores_Invalid_Environment_Path(string value)
        {
            string expected = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "PrintWork");
            Assert.Equal(expected, LocalConfigStore.ResolveBaseDirectory(null, value));
        }

        [Fact]
        public void InstanceSuffix_Is_Empty_Without_Override_And_Distinct_Per_Folder()
        {
            Assert.Equal(string.Empty, LocalConfigStore.InstanceSuffix(null));
            Assert.Equal(string.Empty, LocalConfigStore.InstanceSuffix("  "));

            string a = LocalConfigStore.InstanceSuffix(@"C:\dev\A");
            string b = LocalConfigStore.InstanceSuffix(@"C:\dev\B");
            Assert.StartsWith("_", a, StringComparison.Ordinal);
            Assert.NotEqual(a, b);
            Assert.Equal(a, LocalConfigStore.InstanceSuffix(@"c:\DEV\a\"));

            // Invalid override or the default folder means the same data folder as a normal start.
            Assert.Equal(string.Empty, LocalConfigStore.InstanceSuffix("bad|path"));
            string normal = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PrintWork");
            Assert.Equal(string.Empty, LocalConfigStore.InstanceSuffix(normal));
        }

        [Fact]
        public void Parameterless_Constructor_Reads_Data_Dir_From_Environment()
        {
            string root = Path.Combine(Path.GetTempPath(), "pw-envdir-" + Guid.NewGuid().ToString("N"));
            string? previous = Environment.GetEnvironmentVariable(LocalConfigStore.DataDirEnvironmentVariable);
            try
            {
                Environment.SetEnvironmentVariable(LocalConfigStore.DataDirEnvironmentVariable, root);
                var store = new LocalConfigStore();
                Assert.Equal(root, store.BaseDirectory);
                Assert.Equal(Path.Combine(root, "logs"), store.LogsDirectory);
            }
            finally
            {
                Environment.SetEnvironmentVariable(LocalConfigStore.DataDirEnvironmentVariable, previous);
            }
        }

        [Fact]
        public void Logs_Are_Written_Under_The_Resolved_Directory()
        {
            string root = Path.Combine(Path.GetTempPath(), "pw-datadir-" + Guid.NewGuid().ToString("N"));
            try
            {
                var store = new LocalConfigStore(root);
                store.LogInfo("data dir override test");
                Assert.Equal(Path.Combine(root, "logs"), store.LogsDirectory);
                Assert.True(Directory.Exists(store.LogsDirectory));
                Assert.NotEmpty(Directory.GetFiles(store.LogsDirectory));
            }
            finally
            {
                if (Directory.Exists(root))
                {
                    Directory.Delete(root, true);
                }
            }
        }
    }
}
