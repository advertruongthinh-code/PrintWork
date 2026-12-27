using System;
using System.Collections.Generic;
using System.Linq;
using PrintWork.Deployer.Core.Contracts;
using PrintWork.Deployer.Core.Services;
using Xunit;

namespace PrintWork.Deployer.Core.Tests
{
    internal static class BackupFactory
    {
        public const string DeploymentId = "3f2a9c1e-7b4d-4e8a-9c3b-1a2b3c4d5e6f";

        public const string Sha = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";

        public static readonly DateTime Base = new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc);

        public static IReadOnlyList<BackupEntry> Entries(params (int day, BackupReason reason, string integrity, int schema)[] specs)
        {
            var files = new List<RemoteFileInfo>();
            var texts = new Dictionary<string, string>();
            foreach (var s in specs)
            {
                DateTime created = Base.AddDays(s.day);
                string name = BackupCatalog.BuildName("1.1.0", s.schema, created);
                files.Add(new RemoteFileInfo(name, 100, created, false));
                var d = new BackupDescriptor("1.1.0", s.schema, DeploymentId, created, "admin", s.reason, Sha, 100, s.integrity, Sha);
                texts[BackupCatalog.DescriptorNameFor(name)] = d.ToJson();
            }

            return BackupCatalog.Build(files, texts);
        }

        public static IReadOnlyList<BackupEntry> Entries(params (int day, BackupReason reason)[] specs) =>
            Entries(specs.Select(s => (s.day, s.reason, "ok", 6)).ToArray());
    }

    public sealed class BackupCatalogTests
    {
        private static readonly DateTime T0 = new DateTime(2026, 11, 29, 1, 2, 3, DateTimeKind.Utc);

        [Fact]
        public void Name_and_descriptor_name_follow_the_design()
        {
            string name = BackupCatalog.BuildName("1.1.0-rc.2", 6, T0);
            Assert.Equal("printwork-db-1.1.0-rc.2-s6-20261129T010203Z.sqlite", name);
            Assert.Equal(name + ".json", BackupCatalog.DescriptorNameFor(name));
        }

        [Fact]
        public void Only_prefixed_sqlite_files_are_listed_and_other_names_are_ignored()
        {
            var files = new List<RemoteFileInfo>
            {
                new RemoteFileInfo(BackupCatalog.BuildName("1.1.0", 6, T0), 10, T0, false),
                new RemoteFileInfo("archive", 0, T0, true),
                new RemoteFileInfo("acl", 0, T0, true),
                new RemoteFileInfo("printwork-20261129.sqlite", 10, T0, false),
                new RemoteFileInfo("printwork-db-1.1-s6-20261129T010203Z.sqlite", 10, T0, false),
                new RemoteFileInfo("printwork-db-1.1.0-s6-20261129T010203Z.sqlite.bak", 10, T0, false),
                new RemoteFileInfo("printwork-db-1.1.0-s6-20261129T010203Z.sqlite.json", 10, T0, false),
                new RemoteFileInfo("report.zip", 10, T0, false),
            };
            IReadOnlyList<BackupEntry> entries = BackupCatalog.Build(files, new Dictionary<string, string>());
            Assert.Single(entries);
            Assert.Equal(BackupStatus.MissingDescriptor, entries[0].Status);
        }

        [Fact]
        public void A_backup_of_a_two_digit_schema_is_listed_and_verified()
        {
            BackupEntry entry = Assert.Single(BackupFactory.Entries((0, BackupReason.PreUpgrade, "ok", 10)));
            Assert.Equal("printwork-db-1.1.0-s10-20261101T000000Z.sqlite", entry.Name);
            Assert.Equal((BackupStatus.Verified, 10), (entry.Status, entry.Descriptor!.SchemaVersion));
        }

        [Fact]
        public void A_directory_with_a_backup_name_is_ignored()
        {
            var files = new List<RemoteFileInfo> { new RemoteFileInfo(BackupCatalog.BuildName("1.1.0", 6, T0), 0, T0, true) };
            Assert.Empty(BackupCatalog.Build(files, new Dictionary<string, string>()));
        }

        [Fact]
        public void Descriptor_states_are_classified()
        {
            string name = BackupCatalog.BuildName("1.1.0", 6, T0);
            var file = new[] { new RemoteFileInfo(name, 100, T0, false) };
            string good = new BackupDescriptor("1.1.0", 6, BackupFactory.DeploymentId, T0, "admin", BackupReason.Manual, BackupFactory.Sha, 100, "ok", BackupFactory.Sha).ToJson();

            BackupStatus Status(string? text) => BackupCatalog.Build(
                file, text is null ? new Dictionary<string, string>() : new Dictionary<string, string> { [name + ".json"] = text })[0].Status;

            Assert.Equal(BackupStatus.Verified, Status(good));
            Assert.Equal(BackupStatus.MissingDescriptor, Status(null));
            Assert.Equal(BackupStatus.InvalidDescriptor, Status("{}"));
            Assert.Equal(BackupStatus.DescriptorMismatch, Status(good.Replace("\"size\": 100", "\"size\": 99")));
            Assert.Equal(BackupStatus.DescriptorMismatch, Status(good.Replace("\"schema_version\": 6", "\"schema_version\": 7")));
            Assert.Equal(BackupStatus.DescriptorMismatch, Status(good.Replace("2026-11-29T01:02:03Z", "2026-11-29T01:02:04Z")));
            Assert.Equal(BackupStatus.IntegrityFailed, Status(good.Replace("\"ok\"", "\"row 1 missing\"")));
        }

        [Fact]
        public void A_file_name_with_an_impossible_date_is_skipped_not_fatal()
        {
            var files = new List<RemoteFileInfo>
            {
                new RemoteFileInfo("printwork-db-1.0.0-s5-20261399T256199Z.sqlite", 10, T0, false),
                new RemoteFileInfo(BackupCatalog.BuildName("1.1.0", 6, T0), 10, T0, false),
            };
            Assert.Single(BackupCatalog.Build(files, new Dictionary<string, string>()));
        }

        [Fact]
        public void Entries_are_newest_first()
        {
            IReadOnlyList<BackupEntry> e = BackupFactory.Entries((1, BackupReason.Manual), (3, BackupReason.Manual), (2, BackupReason.Manual));
            Assert.Equal(new[] { 3, 2, 1 }, e.Select(x => (int)(x.CreatedUtc - BackupFactory.Base).TotalDays).ToArray());
        }

        [Fact]
        public void Retention_keeps_the_newest_and_protects_the_newest_pre_upgrade_backup()
        {
            IReadOnlyList<BackupEntry> e = BackupFactory.Entries(
                (1, BackupReason.PreUpgrade), (2, BackupReason.Manual), (3, BackupReason.Manual), (4, BackupReason.Manual), (5, BackupReason.Manual));
            IReadOnlyList<BackupEntry> doomed = BackupCatalog.PlanRetention(e, 2);
            Assert.Equal(new[] { 3, 2 }, doomed.Select(x => (int)(x.CreatedUtc - BackupFactory.Base).TotalDays).ToArray());
        }

        [Fact]
        public void Retention_never_deletes_broken_backups_and_does_not_count_them()
        {
            IReadOnlyList<BackupEntry> e = BackupFactory.Entries(
                (1, BackupReason.Manual, "ok", 6), (2, BackupReason.Manual, "bad", 6), (3, BackupReason.Manual, "ok", 6), (4, BackupReason.Manual, "ok", 6));
            IReadOnlyList<BackupEntry> doomed = BackupCatalog.PlanRetention(e, 2);
            Assert.Single(doomed);
            Assert.Equal(1, (int)(doomed[0].CreatedUtc - BackupFactory.Base).TotalDays);
            Assert.DoesNotContain(doomed, x => x.Status == BackupStatus.IntegrityFailed);
        }

        [Fact]
        public void Retention_default_of_fourteen_and_minimum_of_one()
        {
            IReadOnlyList<BackupEntry> e = BackupFactory.Entries(Enumerable.Range(1, 16).Select(i => (i, BackupReason.Manual)).ToArray());
            Assert.Equal(2, BackupCatalog.PlanRetention(e, 14).Count);
            Assert.Throws<ArgumentOutOfRangeException>(() => BackupCatalog.PlanRetention(e, 0));
        }

        [Fact]
        public void Deploy_state_retention_counts_only_timestamped_folders()
        {
            var dirs = new List<RemoteFileInfo>
            {
                new RemoteFileInfo("20261101T000000Z", 0, T0, true),
                new RemoteFileInfo("20261102T000000Z", 0, T0, true),
                new RemoteFileInfo("20261103T000000Z", 0, T0, true),
                new RemoteFileInfo("deploy.log", 5, T0, false),
                new RemoteFileInfo("permission-matrix-confirmed.json", 5, T0, false),
                new RemoteFileInfo("notes", 0, T0, true),
            };
            Assert.Equal(new[] { "20261101T000000Z" }, BackupCatalog.DeployStateFoldersToDelete(dirs, 2).ToArray());
        }
    }
}
