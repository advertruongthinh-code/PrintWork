using System;
using System.Collections.Generic;
using System.Linq;
using PrintWork.Deployer.Core.Contracts;
using PrintWork.Deployer.Remote.Parsing;
using Xunit;

namespace PrintWork.Deployer.Remote.Tests
{
    // SYNTHETIC SAMPLES: the text below imitates ldbsearch and synoacltool output from the format rules, not from a real DS923+.
    // Replace with captured output when Lat 0 runs (design section 0); until then these only prove the parsers follow the format.
    public sealed class ParserTests
    {
        private static byte[] SidBytes(long authority, params uint[] subs)
        {
            var bytes = new List<byte> { 1, (byte)subs.Length };
            for (int i = 5; i >= 0; i--)
            {
                bytes.Add((byte)((authority >> (8 * i)) & 0xFF));
            }

            foreach (uint s in subs)
            {
                bytes.AddRange(BitConverter.GetBytes(s));
            }

            return bytes.ToArray();
        }

        private static string B64(byte[] bytes) => Convert.ToBase64String(bytes);

        private static readonly byte[] UserSid = SidBytes(5, 21, 1111111111, 2222222222, 3333333333, 1105);
        private static readonly byte[] GroupSid = SidBytes(5, 21, 1111111111, 2222222222, 3333333333, 1106);
        private static readonly byte[] BuiltinUsers = SidBytes(5, 32, 545);

        // ---- LDIF -----------------------------------------------------------------------------------------

        [Fact]
        public void An_entry_with_a_binary_sid_and_nested_groups_is_read()
        {
            string ldif =
                "# record 1\n" +
                "dn: CN=An Nguyen,OU=BENTRE,DC=adver-tt,DC=local\n" +
                "objectSid:: " + B64(UserSid) + "\n" +
                "tokenGroups:: " + B64(GroupSid) + "\n" +
                "tokenGroups:: " + B64(BuiltinUsers) + "\n" +
                "\n" +
                "# returned 1 records\n" +
                "# 1 entries\n";
            IReadOnlyList<LdifEntry> entries = LdifParser.Parse(ldif);
            LdifEntry e = Assert.Single(entries);
            Assert.Equal("CN=An Nguyen,OU=BENTRE,DC=adver-tt,DC=local", e.Dn);
            Assert.Equal(new[] { "S-1-5-21-1111111111-2222222222-3333333333-1105" }, e.Sids("objectSid").ToArray());
            Assert.Equal(
                new[] { "S-1-5-21-1111111111-2222222222-3333333333-1106", "S-1-5-32-545" },
                e.Sids("tokenGroups").ToArray());
        }

        [Fact]
        public void Attribute_names_are_case_insensitive_and_text_sids_are_accepted()
        {
            LdifEntry e = Assert.Single(LdifParser.Parse("dn: CN=G,DC=x\nOBJECTSID: S-1-5-32-545\nsAMAccountName: Users\n"));
            Assert.Equal(new[] { "S-1-5-32-545" }, e.Sids("objectSid").ToArray());
            Assert.Equal("Users", e.First("samaccountname"));
            Assert.Empty(e.Get("missing"));
        }

        [Fact]
        public void A_folded_line_continues_the_line_before_it()
        {
            LdifEntry e = Assert.Single(LdifParser.Parse("dn: CN=Very Long,\n OU=Name,DC=adver-tt,DC=local\ndescription: part one\n  and two\n"));
            Assert.Equal("CN=Very Long,OU=Name,DC=adver-tt,DC=local", e.Dn);
            Assert.Equal("part one and two", e.First("description"));
        }

        [Fact]
        public void Several_entries_split_at_blank_lines_and_crlf_is_fine()
        {
            IReadOnlyList<LdifEntry> entries = LdifParser.Parse("dn: CN=A,DC=x\r\nsAMAccountName: A\r\n\r\ndn: CN=B,DC=x\r\nsAMAccountName: B\r\n");
            Assert.Equal(new[] { "A", "B" }, entries.Select(e => e.First("sAMAccountName")!).ToArray());
        }

        [Fact]
        public void Samba_search_references_do_not_become_directory_entries()
        {
            const string ldif = "dn: CN=A,DC=example,DC=test\nsAMAccountName: A\n\n" +
                "# Referral\nref: ldap://example.test/DC=DomainDnsZones,DC=example,DC=test\n\n" +
                "dn: CN=B,DC=example,DC=test\nsAMAccountName: B\n\n" +
                "# Referral\nref: ldap://example.test/CN=Configuration,DC=example,DC=test\n";
            Assert.Equal(new[] { "A", "B" }, LdifParser.Parse(ldif).Select(entry => entry.First("sAMAccountName")).ToArray());
        }

        [Fact]
        public void A_utf8_value_in_base64_is_decoded()
        {
            string name = "Nguy\u1ec5n V\u0103n An";
            string b64 = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(name));
            LdifEntry e = Assert.Single(LdifParser.Parse("dn: CN=x\ndisplayName:: " + b64 + "\n"));
            Assert.Equal(name, e.First("displayName"));
        }

        [Theory]
        [InlineData("attr: value-before-any-dn\n")]
        [InlineData("ref: https://example.test/directory\n")]
        [InlineData("ref: ldap://\n")]
        [InlineData("ref: ldap://example.test/CN=Broken Name\n")]
        [InlineData("ref: ldap://example.test/CN=Broken%ZZ\n")]
        [InlineData("ref: ldap://example.test/CN=Example#fragment\n")]
        [InlineData("not ldif at all\n")]
        [InlineData("dn: CN=x\nobjectSid:: !!!not-base64!!!\n")]
        public void Output_that_is_not_ldif_is_an_error_not_an_empty_list(string text)
        {
            Assert.Equal(DeployerErrorCode.StepFailed, Assert.Throws<DeployerException>(() => LdifParser.Parse(text)).Code);
        }

        [Fact]
        public void A_line_that_starts_with_a_space_after_a_blank_line_is_not_glued_to_the_entry_before()
        {
            Assert.Equal(DeployerErrorCode.StepFailed, Assert.Throws<DeployerException>(() => LdifParser.Parse("dn: CN=A,DC=x\n\n x: y\n")).Code);
        }

        [Fact]
        public void A_name_that_is_not_valid_utf8_is_an_error_but_a_binary_sid_is_fine()
        {
            string badDn = Convert.ToBase64String(new byte[] { 0xFF, 0xFE, 0x41 });
            Assert.Throws<DeployerException>(() => LdifParser.Parse("dn:: " + badDn + "\n"));
            LdifEntry e = Assert.Single(LdifParser.Parse("dn: CN=x\nobjectSid:: " + B64(UserSid) + "\n"));
            Assert.Single(e.Sids("objectSid"));
        }

        [Fact]
        public void A_value_that_is_not_a_sid_is_an_error_never_skipped()
        {
            LdifEntry bad = Assert.Single(LdifParser.Parse("dn: CN=x\nobjectSid: hello\n"));
            Assert.Equal(DeployerErrorCode.RoleMappingInvalid, Assert.Throws<DeployerException>(() => bad.Sids("objectSid")).Code);

            byte[] truncated = SidBytes(5, 21, 1, 2, 3).Take(12).ToArray();
            LdifEntry bin = Assert.Single(LdifParser.Parse("dn: CN=x\nobjectSid:: " + B64(truncated) + "\n"));
            Assert.Throws<DeployerException>(() => bin.Sids("objectSid"));
        }

        [Fact]
        public void Sid_bytes_follow_the_windows_layout_for_a_large_sub_authority()
        {
            Assert.Equal("S-1-5-21-4294967295-1-2", LdifParser.SidFromBytes(SidBytes(5, 21, 4294967295u, 1, 2)));
            Assert.Throws<DeployerException>(() => LdifParser.SidFromBytes(new byte[] { 2, 1, 0, 0, 0, 0, 0, 5, 1, 0, 0, 0 }));
        }

        // ---- synoacltool ----------------------------------------------------------------------------------

        [Fact]
        public void Synology_acl_inheritance_level_is_parsed()
        {
            var inherited = Assert.Single(SynoAclParser.Parse("[0] group:STAFF:allow:r-x---a-R-c--:fd-- (level:2)\n"));
            Assert.Equal(2, inherited.InheritanceLevel);
            Assert.True(inherited.IsInherited);
            Assert.False(Assert.Single(SynoAclParser.Parse("[0] user:staff:allow:rw:fd-- (level:0)\n")).IsInherited);
        }

        private const string AclSample =
            "Linux ACL (not directory):\n" +
            "[0] user:admin:allow:rwxpdDaARWcCo:fd--\n" +
            "[1] group:printwork-design:allow:rwxpdDaARWc--:fd--\n" +
            "[2] group:interns:deny:-w-----------:fd--\n" +
            "[3] everyone::allow:r-x---a-R-c---:fdi-\n";

        [Fact]
        public void Acl_lines_are_read_with_kind_name_effect_and_flags()
        {
            IReadOnlyList<SynoAclLine> lines = SynoAclParser.Parse(AclSample);
            Assert.Equal(4, lines.Count);
            Assert.Equal(("user", "admin", AclEffect.Allow), (lines[0].Kind, lines[0].Name, lines[0].Effect));
            Assert.Equal(("group", "interns", AclEffect.Deny), (lines[2].Kind, lines[2].Name, lines[2].Effect));
            Assert.Equal("everyone", lines[3].Kind);
            Assert.Equal(string.Empty, lines[3].Name);
            Assert.True(lines[3].InheritOnly);
            Assert.False(lines[3].IsInherited);
            Assert.False(lines[0].IsInherited);
        }

        [Fact]
        public void Read_and_write_letters_become_rights()
        {
            IReadOnlyList<SynoAclLine> lines = SynoAclParser.Parse(AclSample);
            Assert.Equal(PermissionRights.Read | PermissionRights.Write, lines[0].ToRights());
            Assert.Equal(PermissionRights.Write, lines[2].ToRights());
            Assert.Equal(PermissionRights.Read, lines[3].ToRights());
        }

        [Fact]
        public void Text_without_entries_is_an_empty_acl_but_a_broken_entry_line_is_an_error()
        {
            Assert.Empty(SynoAclParser.Parse("Linux ACL (not directory):\n"));
            Assert.Empty(SynoAclParser.Parse(string.Empty));
            Assert.Equal(DeployerErrorCode.StepFailed, Assert.Throws<DeployerException>(() => SynoAclParser.Parse("[0] user:admin:allow\n")).Code);
            Assert.Throws<DeployerException>(() => SynoAclParser.Parse("[1] user:admin:maybe:rw:fd--\n"));
            Assert.Throws<DeployerException>(() => SynoAclParser.Parse("[99999999999] user:admin:allow:rw:fd--\n"));
        }

        [Theory]
        [InlineData("synoacltool: Get ACL failed\n")]
        [InlineData("Permission denied\n")]
        public void Non_blank_output_without_entries_or_a_header_is_an_error_not_an_empty_acl(string text)
        {
            Assert.Equal(DeployerErrorCode.StepFailed, Assert.Throws<DeployerException>(() => SynoAclParser.Parse(text)).Code);
        }

        private const string ShareSample =
            "SYNOSHARE data dump:\n" +
            "Name .......[XuatFile]\n" +
            "Path .......[/volume1/XuatFile]\n" +
            "Deny list ..[EXAMPLE\\temp]\n" +
            "RW list ....[@EXAMPLE\\Design Staff,EXAMPLE\\small-user]\n" +
            "RO list ....[@EXAMPLE\\Office Staff]\n" +
            "WinShare .....[yes]\n" +
            "ACL ..........[yes]\n" +
            "Permit .......[yes]\n" +
            "Skip smb perm.[no]\n";

        [Fact]
        public void Synology_share_reads_explicit_deny_read_write_and_read_only_principals()
        {
            SynoShareSnapshot share = SynoShareParser.Parse(ShareSample);
            Assert.Equal("XuatFile", share.Name);
            Assert.Equal("/volume1/XuatFile", share.Path);
            Assert.True(share.CanCompareSmb);
            Assert.Collection(share.Entries,
                entry => Assert.Equal(("EXAMPLE\\temp", MappingEntryKind.User, AclEffect.Deny, PermissionRights.Read | PermissionRights.Write),
                    (entry.Name, entry.Kind, entry.Effect, entry.Rights)),
                entry => Assert.Equal(("EXAMPLE\\Design Staff", MappingEntryKind.Group, AclEffect.Allow, PermissionRights.Read | PermissionRights.Write),
                    (entry.Name, entry.Kind, entry.Effect, entry.Rights)),
                entry => Assert.Equal(("EXAMPLE\\small-user", MappingEntryKind.User), (entry.Name, entry.Kind)),
                entry => Assert.Equal(("EXAMPLE\\Office Staff", PermissionRights.Read), (entry.Name, entry.Rights)));
        }

        [Fact]
        public void Ignored_or_disabled_smb_permissions_do_not_claim_an_effective_result()
        {
            Assert.False(SynoShareParser.Parse(ShareSample.Replace("WinShare .....[yes]", "WinShare .....[no]")).CanCompareSmb);
            Assert.False(SynoShareParser.Parse(ShareSample.Replace("Skip smb perm.[no]", "Skip smb perm.[yes]")).CanCompareSmb);
            Assert.False(SynoShareParser.Parse(ShareSample.Replace("Skip smb perm.[no]\n", string.Empty)).CanCompareSmb);
        }

        [Fact]
        public void Incomplete_duplicate_or_malformed_privileges_are_not_an_empty_allow_list()
        {
            Assert.Throws<DeployerException>(() => SynoShareParser.Parse(ShareSample.Replace("Deny list ..[EXAMPLE\\temp]\n", string.Empty)));
            Assert.Throws<DeployerException>(() => SynoShareParser.Parse(ShareSample + "Deny list ..[]\n"));
            Assert.Throws<DeployerException>(() => SynoShareParser.Parse(ShareSample.Replace("[EXAMPLE\\temp]", "[@]")));
        }
    }
}
