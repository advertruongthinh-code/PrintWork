using System.Collections.Generic;
using System.Linq;
using PrintWork.Deployer.Core.Contracts;
using PrintWork.Deployer.Core.Services;
using Xunit;

namespace PrintWork.Deployer.Core.Tests
{
    public sealed class PermissionEvaluatorTests
    {
        private const PermissionRights R = PermissionRights.Read;
        private const PermissionRights W = PermissionRights.Write;
        private const PermissionRights RW = PermissionRights.Read | PermissionRights.Write;

        private static AclEntry Allow(string sid, PermissionRights r, bool inherited = false) => new AclEntry(sid, AclEffect.Allow, r, inherited);

        private static AclEntry Deny(string sid, PermissionRights r) => new AclEntry(sid, AclEffect.Deny, r, false);

        private static HashSet<string> Sids(params string[] s) => new HashSet<string>(s);

        [Fact]
        public void A_member_gets_the_allowed_rights_of_any_of_its_groups()
        {
            var control = new FolderAccessControl(null, new[] { Allow("g1", R), Allow("g2", W) });
            Assert.Equal(RW, PermissionEvaluator.Effective(Sids("user", "g1", "g2"), control));
            Assert.Equal(R, PermissionEvaluator.Effective(Sids("user", "g1"), control));
            Assert.Equal(PermissionRights.None, PermissionEvaluator.Effective(Sids("user"), control));
        }

        [Fact]
        public void A_deny_wins_over_an_allow_in_either_order()
        {
            var denyFirst = new FolderAccessControl(null, new[] { Deny("g1", W), Allow("g1", RW) });
            var allowFirst = new FolderAccessControl(null, new[] { Allow("g1", RW), Deny("g1", W) });
            Assert.Equal(R, PermissionEvaluator.Effective(Sids("g1"), denyFirst));
            Assert.Equal(R, PermissionEvaluator.Effective(Sids("g1"), allowFirst));
        }

        [Fact]
        public void A_deny_on_one_group_beats_an_allow_on_another_group_of_the_same_user()
        {
            var control = new FolderAccessControl(null, new[] { Allow("staff", RW), Deny("interns", W) });
            Assert.Equal(R, PermissionEvaluator.Effective(Sids("staff", "interns"), control));
        }

        [Fact]
        public void Inherited_lines_count_like_direct_ones()
        {
            var control = new FolderAccessControl(null, new[] { Allow("g1", R, inherited: true) });
            Assert.Equal(R, PermissionEvaluator.Effective(Sids("g1"), control));
        }

        [Fact]
        public void The_share_list_and_the_acl_must_both_allow()
        {
            var control = new FolderAccessControl(new[] { Allow("g1", R) }, new[] { Allow("g1", RW) });
            Assert.Equal(R, PermissionEvaluator.Effective(Sids("g1"), control));
            var shareDenies = new FolderAccessControl(new[] { Allow("g1", RW), Deny("g1", RW) }, new[] { Allow("g1", RW) });
            Assert.Equal(PermissionRights.None, PermissionEvaluator.Effective(Sids("g1"), shareDenies));
        }

        [Fact]
        public void A_designer_who_is_also_in_office_keeps_the_design_write_allowance()
        {
            var roles = new[] { PermissionSubject.DesignStaff, PermissionSubject.OfficeStaff };
            Assert.Equal(RW, PermissionStandard.Default.ExpectedFor(PermissionFolder.XuatFile, roles));
            Assert.Equal(R, PermissionStandard.Default.ExpectedFor(PermissionFolder.SanXuat, roles));
        }

        [Fact]
        public void A_folder_that_is_not_shared_is_judged_by_its_acl_alone()
        {
            var control = new FolderAccessControl(null, new[] { Allow("g1", RW) });
            Assert.Equal(RW, PermissionEvaluator.Effective(Sids("g1"), control));
        }

        // ---- the matrix ----------------------------------------------------------------------------------

        private static FolderAccessControl Folder(params AclEntry[] acl) => new FolderAccessControl(null, acl);

        private static PermissionReport Diagnose(
            Dictionary<PermissionSubject, ISet<string>?> sids,
            Dictionary<PermissionFolder, FolderAccessControl> folders,
            Dictionary<PermissionFolder, PermissionRights>? probe) =>
            PermissionEvaluator.Diagnose(PermissionStandard.Default, s => sids.TryGetValue(s, out ISet<string>? v) ? v : null, f => folders[f], probe);

        private static Dictionary<PermissionFolder, FolderAccessControl> StandardFolders() => new Dictionary<PermissionFolder, FolderAccessControl>
        {
            [PermissionFolder.XuatFile] = Folder(Allow("design", RW), Allow("office", R)),
            [PermissionFolder.SanXuat] = Folder(Allow("design", R), Allow("office", R), Allow("workshop", R)),
            [PermissionFolder.DataAndBackup] = Folder(Allow("svc", RW)),
        };

        private static Dictionary<PermissionSubject, ISet<string>?> AllSubjects() => new Dictionary<PermissionSubject, ISet<string>?>
        {
            [PermissionSubject.DesignStaff] = Sids("design"),
            [PermissionSubject.OfficeStaff] = Sids("office"),
            [PermissionSubject.WorkshopOperator] = Sids("workshop"),
        };

        private static Dictionary<PermissionFolder, PermissionRights> GoodProbe() => new Dictionary<PermissionFolder, PermissionRights>
        {
            [PermissionFolder.XuatFile] = R,
            [PermissionFolder.SanXuat] = RW,
            [PermissionFolder.DataAndBackup] = RW,
        };

        [Fact]
        public void A_folder_set_up_to_the_standard_has_no_findings()
        {
            PermissionReport report = Diagnose(AllSubjects(), StandardFolders(), GoodProbe());
            Assert.Empty(report.Findings);
            Assert.Empty(report.SkippedSubjects);
            Assert.Empty(report.UntestedFolders);
            Assert.False(report.HasErrors);
        }

        [Fact]
        public void Too_few_rights_for_a_calculated_subject_is_only_a_warning()
        {
            Dictionary<PermissionFolder, FolderAccessControl> folders = StandardFolders();
            folders[PermissionFolder.XuatFile] = Folder(Allow("design", R), Allow("office", R));
            PermissionReport report = Diagnose(AllSubjects(), folders, GoodProbe());
            PermissionFinding f = Assert.Single(report.Findings);
            Assert.Equal(PermissionSubject.DesignStaff, f.Cell.Subject);
            Assert.Equal(FindingKind.MissingRights, f.Kind);
            Assert.Equal(FindingSeverity.Warning, f.Severity);
            Assert.False(report.HasErrors);
        }

        [Fact]
        public void Too_many_rights_are_reported_as_excess()
        {
            Dictionary<PermissionFolder, FolderAccessControl> folders = StandardFolders();
            folders[PermissionFolder.DataAndBackup] = Folder(Allow("svc", RW), Allow("office", R));
            PermissionReport report = Diagnose(AllSubjects(), folders, GoodProbe());
            PermissionFinding f = Assert.Single(report.Findings);
            Assert.Equal(PermissionSubject.OfficeStaff, f.Cell.Subject);
            Assert.Equal(PermissionFolder.DataAndBackup, f.Cell.Folder);
            Assert.Equal(FindingKind.ExcessRights, f.Kind);
            Assert.True(f.Cell.Inferred);
        }

        [Fact]
        public void A_failed_server_probe_is_an_error_and_a_missing_one_is_listed_as_untested()
        {
            Dictionary<PermissionFolder, PermissionRights> probe = GoodProbe();
            probe[PermissionFolder.SanXuat] = R;
            PermissionReport bad = Diagnose(AllSubjects(), StandardFolders(), probe);
            PermissionFinding f = Assert.Single(bad.Findings);
            Assert.Equal(PermissionSubject.ServerAccount, f.Cell.Subject);
            Assert.Equal(FindingSeverity.Error, f.Severity);
            Assert.True(bad.HasErrors);

            probe.Remove(PermissionFolder.DataAndBackup);
            Assert.Equal(new[] { PermissionFolder.DataAndBackup }, Diagnose(AllSubjects(), StandardFolders(), probe).UntestedFolders.ToArray());
            Assert.Equal(3, Diagnose(AllSubjects(), StandardFolders(), null).UntestedFolders.Count);
        }

        [Fact]
        public void A_subject_without_sids_is_skipped_not_judged()
        {
            Dictionary<PermissionSubject, ISet<string>?> sids = AllSubjects();
            sids.Remove(PermissionSubject.DesignStaff);
            Dictionary<PermissionFolder, FolderAccessControl> folders = StandardFolders();
            folders[PermissionFolder.XuatFile] = Folder(Allow("office", R));
            PermissionReport report = Diagnose(sids, folders, GoodProbe());
            Assert.Empty(report.Findings);
            Assert.Equal(new[] { PermissionSubject.DesignStaff }, report.SkippedSubjects.ToArray());
        }

        [Fact]
        public void An_empty_sid_set_is_skipped_like_a_missing_one()
        {
            Dictionary<PermissionSubject, ISet<string>?> sids = AllSubjects();
            sids[PermissionSubject.DesignStaff] = Sids();
            PermissionReport report = Diagnose(sids, StandardFolders(), GoodProbe());
            Assert.Empty(report.Findings);
            Assert.Equal(new[] { PermissionSubject.DesignStaff }, report.SkippedSubjects.ToArray());
        }

        [Fact]
        public void Extra_rights_found_by_the_server_probe_warn_but_never_block()
        {
            Dictionary<PermissionFolder, PermissionRights> probe = GoodProbe();
            probe[PermissionFolder.XuatFile] = RW;
            PermissionReport report = Diagnose(AllSubjects(), StandardFolders(), probe);
            PermissionFinding f = Assert.Single(report.Findings);
            Assert.Equal(FindingKind.ExcessRights, f.Kind);
            Assert.Equal(FindingSeverity.Warning, f.Severity);
            Assert.False(report.HasErrors);
        }

        [Fact]
        public void A_deny_for_a_sid_the_subject_does_not_hold_does_not_apply_and_empty_share_gives_nothing()
        {
            var control = new FolderAccessControl(null, new[] { Allow("g1", RW), Deny("other", RW) });
            Assert.Equal(RW, PermissionEvaluator.Effective(Sids("g1"), control));
            var emptyShare = new FolderAccessControl(new AclEntry[0], new[] { Allow("g1", RW) });
            Assert.Equal(PermissionRights.None, PermissionEvaluator.Effective(Sids("g1"), emptyShare));
        }

        [Fact]
        public void Sids_compare_ignoring_case()
        {
            var control = new FolderAccessControl(null, new[] { Allow("S-1-5-21-ABC-1105", R) });
            Assert.Equal(R, PermissionEvaluator.Effective(new HashSet<string> { "s-1-5-21-abc-1105" }, control));
        }

        [Fact]
        public void The_matrix_has_every_subject_and_folder_once_and_marks_the_guesses()
        {
            PermissionStandard m = PermissionStandard.Default;
            Assert.Equal(12, m.Cells.Count);
            Assert.Equal(12, m.Cells.Select(c => (c.Subject, c.Folder)).Distinct().Count());
            Assert.All(m.Cells.Where(c => c.Subject == PermissionSubject.ServerAccount), c => Assert.Equal(ResultSource.Tested, c.Source));
            Assert.All(m.Cells.Where(c => c.Subject != PermissionSubject.ServerAccount), c => Assert.Equal(ResultSource.Computed, c.Source));
            Assert.Equal(64, m.Hash().Length);
        }

        [Fact]
        public void The_standard_matrix_is_exactly_the_one_in_the_design()
        {
            // Subject, folder, expected rights, inferred (*): section 3 of the design. Editing the matrix must edit this table too.
            var expected = new[]
            {
                (PermissionSubject.DesignStaff, PermissionFolder.XuatFile, RW, false),
                (PermissionSubject.DesignStaff, PermissionFolder.SanXuat, R, true),
                (PermissionSubject.DesignStaff, PermissionFolder.DataAndBackup, PermissionRights.None, true),
                (PermissionSubject.OfficeStaff, PermissionFolder.XuatFile, R, false),
                (PermissionSubject.OfficeStaff, PermissionFolder.SanXuat, R, false),
                (PermissionSubject.OfficeStaff, PermissionFolder.DataAndBackup, PermissionRights.None, true),
                (PermissionSubject.WorkshopOperator, PermissionFolder.XuatFile, PermissionRights.None, true),
                (PermissionSubject.WorkshopOperator, PermissionFolder.SanXuat, R, false),
                (PermissionSubject.WorkshopOperator, PermissionFolder.DataAndBackup, PermissionRights.None, true),
                (PermissionSubject.ServerAccount, PermissionFolder.XuatFile, R, false),
                (PermissionSubject.ServerAccount, PermissionFolder.SanXuat, RW, false),
                (PermissionSubject.ServerAccount, PermissionFolder.DataAndBackup, RW, false),
            };
            foreach ((PermissionSubject s, PermissionFolder f, PermissionRights r, bool inferred) in expected)
            {
                MatrixCell cell = PermissionStandard.Default.Cell(s, f);
                Assert.Equal(r, cell.Expected);
                Assert.Equal(inferred, cell.Inferred);
            }
        }

        [Fact]
        public void Changing_any_field_of_any_cell_changes_the_matrix_hash()
        {
            string baseline = PermissionStandard.Default.Hash();
            for (int i = 0; i < PermissionStandard.Default.Cells.Count; i++)
            {
                MatrixCell c = PermissionStandard.Default.Cells[i];
                foreach (MatrixCell changed in new[]
                {
                    new MatrixCell(c.Subject, c.Folder, c.Expected ^ W, c.Source, c.Inferred),
                    new MatrixCell(c.Subject, c.Folder, c.Expected, c.Source == ResultSource.Tested ? ResultSource.Computed : ResultSource.Tested, c.Inferred),
                    new MatrixCell(c.Subject, c.Folder, c.Expected, c.Source, !c.Inferred),
                })
                {
                    PermissionStandard mutated = PermissionStandard.Create(PermissionStandard.Default.Cells.Select((x, j) => j == i ? changed : x));
                    Assert.NotEqual(baseline, mutated.Hash());
                }
            }
        }
    }
}
