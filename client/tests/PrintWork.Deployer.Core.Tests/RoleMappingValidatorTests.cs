using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using PrintWork.Deployer.Core.Contracts;
using PrintWork.Deployer.Core.Services;
using Xunit;

namespace PrintWork.Deployer.Core.Tests
{
    public sealed class RoleMappingValidatorTests
    {
        private const string Domain = "S-1-5-21-111-222-333";

        private static string Json(params (string Sid, string Kind, string Role)[] entries)
        {
            var sb = new StringBuilder("{\"schema_version\":1,\"entries\":[");
            sb.Append(string.Join(",", entries.Select(e =>
                "{\"sid\":\"" + e.Sid + "\",\"kind\":\"" + e.Kind + "\",\"role\":\"" + e.Role + "\"}")));
            return sb.Append("]}").ToString();
        }

        private static RoleMappingFile Standard() => RoleMappingFile.Parse(Json(
            (Domain + "-1105", "group", "manager"),
            (Domain + "-1106", "group", "coordinator"),
            (Domain + "-1107", "group", "operator"),
            (Domain + "-1200", "user", "coordinator")));

        [Fact]
        public void Shared_server_vectors_resolve_and_hash_identically()
        {
            using JsonDocument doc = TestSupport.LoadFixture("role_mapping_vectors.json");
            int count = 0;
            foreach (JsonElement v in doc.RootElement.EnumerateArray())
            {
                count++;
                string name = v.GetProperty("name").GetString()!;
                string json = "{\"schema_version\":1,\"entries\":[" + string.Join(",", v.GetProperty("entries").EnumerateArray().Select(e =>
                    "{\"sid\":\"" + e.GetProperty("sid").GetString() + "\",\"kind\":\"" + e.GetProperty("kind").GetString()
                    + "\",\"role\":\"" + e.GetProperty("role").GetString() + "\"}")) + "]}";
                RoleMappingFile mapping = RoleMappingFile.Parse(json);

                Assert.True(v.GetProperty("canonical_hash").GetString() == mapping.CanonicalHash(), name);

                RoleResolutionResult result = mapping.Resolve(v.GetProperty("sids").EnumerateArray().Select(s => s.GetString()!));
                string expected = v.GetProperty("expected").GetString()!;
                string actual = result.Outcome switch
                {
                    RoleResolutionOutcome.Unmapped => "unmapped",
                    RoleResolutionOutcome.Conflict => "conflict",
                    _ => RoleMappingFile.RoleName(result.Role!.Value),
                };
                Assert.True(expected == actual, name);
            }

            Assert.True(count >= 7);
        }

        [Fact]
        public void Display_names_and_updated_time_do_not_change_the_hash()
        {
            string plain = Json((Domain + "-1105", "group", "manager"));
            string decorated = "{\"schema_version\":1,\"updated_utc\":\"2026-11-29T00:00:00Z\",\"entries\":[{\"sid\":\""
                + Domain + "-1105\",\"kind\":\"group\",\"role\":\"manager\",\"display_name_snapshot\":\"Administration Dept.\"}]}";
            Assert.Equal(RoleMappingFile.Parse(plain).CanonicalHash(), RoleMappingFile.Parse(decorated).CanonicalHash());
        }

        [Fact]
        public void Differences_name_the_subject_and_both_roles_and_ignore_a_changed_label()
        {
            string Entry(string rid, string role, string name) =>
                "{\"sid\":\"" + Domain + "-" + rid + "\",\"kind\":\"group\",\"role\":\"" + role + "\",\"display_name_snapshot\":\"" + name + "\"}";
            RoleMappingFile Parse(params string[] entries) =>
                RoleMappingFile.Parse("{\"schema_version\":1,\"entries\":[" + string.Join(",", entries) + "]}");

            RoleMappingFile before = Parse(Entry("1", "manager", "Boss"), Entry("2", "coordinator", "Office"), Entry("3", "operator", "Print"), Entry("4", "operator", "Old label"));
            RoleMappingFile now = Parse(Entry("1", "manager", "Boss"), Entry("2", "manager", "Office"), Entry("4", "operator", "New label"), Entry("5", "operator", "Guest"));

            Assert.Equal(
                new (string, PrintWorkRole?, PrintWorkRole?)[]
                {
                    ("Office", PrintWorkRole.Coordinator, PrintWorkRole.Manager),
                    ("Print", PrintWorkRole.Operator, null),
                    ("Guest", null, PrintWorkRole.Operator),
                },
                before.DifferencesTo(now).Select(d => (d.Name, d.Before, d.Now)));
            Assert.Empty(before.DifferencesTo(before));
        }

        [Fact]
        public void Entries_sort_by_byte_order_not_numeric_order()
        {
            RoleMappingFile m = RoleMappingFile.Parse(Json(
                (Domain + "-99", "group", "operator"),
                (Domain + "-1105", "group", "manager")));
            Assert.Equal(Domain + "-1105", m.Entries[0].Sid);
        }

        [Theory]
        [InlineData("{\"schema_version\":2,\"entries\":[]}")]
        [InlineData("{\"schema_version\":1,\"entries\":[],\"extra\":1}")]
        [InlineData("{\"schema_version\":1}")]
        [InlineData("[]")]
        [InlineData("not json")]
        public void Malformed_files_are_rejected(string json)
        {
            Assert.Equal(DeployerErrorCode.RoleMappingInvalid, Assert.Throws<DeployerException>(() => RoleMappingFile.Parse(json)).Code);
        }

        [Theory]
        [InlineData("{\"schema_version\":1,\"updated_utc\":5,\"entries\":[{\"sid\":\"S-1-5-21-1-2-3-1105\",\"kind\":\"group\",\"role\":\"manager\"}]}")]
        [InlineData("{\"schema_version\":1,\"entries\":[],\"entries\":[{\"sid\":\"S-1-5-21-1-2-3-1105\",\"kind\":\"group\",\"role\":\"manager\"}]}")]
        [InlineData("{\"schema_version\":1,\"entries\":[{\"sid\":\"S-1-5-21-1-2-3-1105\",\"kind\":\"group\",\"role\":\"operator\",\"role\":\"manager\"}]}")]
        public void Wrong_types_and_duplicate_keys_are_rejected_like_the_server(string json)
        {
            Assert.Equal(DeployerErrorCode.RoleMappingInvalid, Assert.Throws<DeployerException>(() => RoleMappingFile.Parse(json)).Code);
        }

        [Fact]
        public void Entry_count_and_file_size_limits_are_enforced()
        {
            var many = new StringBuilder("{\"schema_version\":1,\"entries\":[");
            for (int i = 0; i < 4097; i++)
            {
                if (i > 0)
                {
                    many.Append(',');
                }

                many.Append("{\"sid\":\"S-1-5-21-1-2-3-").Append(1000 + i).Append("\",\"kind\":\"user\",\"role\":\"manager\"}");
            }

            many.Append("]}");
            Assert.Equal(DeployerErrorCode.RoleMappingInvalid, Assert.Throws<DeployerException>(() => RoleMappingFile.Parse(many.ToString())).Code);

            string big = "{\"schema_version\":1,\"updated_utc\":\"" + new string('x', 1024 * 1024) + "\",\"entries\":[]}";
            Assert.Equal(DeployerErrorCode.RoleMappingInvalid, Assert.Throws<DeployerException>(() => RoleMappingFile.Parse(big)).Code);
        }

        [Fact]
        public void Duplicate_sid_unknown_values_and_missing_manager_are_rejected()
        {
            Assert.Throws<DeployerException>(() => RoleMappingFile.Parse(Json(
                (Domain + "-1105", "group", "manager"), (Domain + "-1105", "group", "operator"))));
            Assert.Throws<DeployerException>(() => RoleMappingFile.Parse(Json((Domain + "-1105", "group", "boss"))));
            Assert.Throws<DeployerException>(() => RoleMappingFile.Parse(Json((Domain + "-1105", "team", "manager"))));
            Assert.Throws<DeployerException>(() => RoleMappingFile.Parse(Json((Domain + "-1106", "group", "coordinator"))));
        }

        [Theory]
        [InlineData("S-1-5-21-111-222-333-1105", true)]
        [InlineData("S-1-5-32-545", true)]
        [InlineData("S-1-1-0", true)]
        [InlineData("S-1-5-21-111-222-333-01105", false)]
        [InlineData("S-1-5", false)]
        [InlineData("S-2-5-21-1", false)]
        [InlineData("S-1-5-21-4294967296", false)]
        [InlineData("S-1-5-21-1105\n", false)]
        [InlineData("s-1-5-21-1105", false)]
        [InlineData("", false)]
        public void Sid_format_matches_the_server(string sid, bool valid)
        {
            Assert.Equal(valid, RoleMappingFile.IsValidSid(sid));
        }

        [Fact]
        public void User_matching_two_roles_is_an_error_and_unmapped_user_is_a_warning()
        {
            var users = new List<DirectoryUser>
            {
                new DirectoryUser("both", new[] { Domain + "-1105", Domain + "-1107" }),
                new DirectoryUser("nobody", new[] { Domain + "-5000" }),
                new DirectoryUser("fine", new[] { Domain + "-1106" }),
            };

            RoleMappingReport report = new RoleMappingValidator().Analyze(Standard(), users, null);

            Assert.True(report.HasErrors);
            Assert.Contains(report.Issues, i => i.Code == RoleMappingIssueCode.UserConflict && i.IsError && i.Subject == "both");
            Assert.Contains(report.Issues, i => i.Code == RoleMappingIssueCode.UserUnmapped && !i.IsError && i.Subject == "nobody");
            Assert.DoesNotContain(report.Issues, i => i.Subject == "fine");
        }

        [Fact]
        public void Broad_groups_are_warned_about()
        {
            RoleMappingFile m = RoleMappingFile.Parse(Json(
                (Domain + "-1105", "group", "manager"),
                (Domain + "-513", "group", "operator"),
                ("S-1-5-11", "group", "operator")));

            RoleMappingReport report = new RoleMappingValidator().Analyze(m, Array.Empty<DirectoryUser>(), null);

            Assert.False(report.HasErrors);
            Assert.Equal(2, report.Issues.Count(i => i.Code == RoleMappingIssueCode.BroadGroup));
        }

        [Fact]
        public void Orphan_sids_warn_and_losing_every_manager_blocks()
        {
            var known = new Dictionary<string, string>
            {
                [Domain + "-1106"] = "Office Dept.",
                [Domain + "-1107"] = "Production Dept.",
            };

            RoleMappingReport report = new RoleMappingValidator().Analyze(Standard(), Array.Empty<DirectoryUser>(), known);

            Assert.Contains(report.Issues, i => i.Code == RoleMappingIssueCode.OrphanSid && i.Subject == Domain + "-1105");
            Assert.Contains(report.Issues, i => i.Code == RoleMappingIssueCode.NoResolvableManager && i.IsError);

            known[Domain + "-1105"] = "Administration Dept.";
            RoleMappingReport fixedReport = new RoleMappingValidator().Analyze(Standard(), Array.Empty<DirectoryUser>(), known);
            Assert.DoesNotContain(fixedReport.Issues, i => i.Code == RoleMappingIssueCode.NoResolvableManager);
        }
    }
}
