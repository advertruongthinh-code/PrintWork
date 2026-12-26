using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using PrintWork.Core.Services;
using Xunit;

namespace PrintWork.Core.Tests
{
    public sealed class HelpContentServiceTests
    {
        private static string FindHelpJsonPath()
        {
            string? dir = AppContext.BaseDirectory;
            while (dir is not null)
            {
                string candidate = Path.Combine(dir, "client", "src", "PrintWork.Desktop", "Resources", "help-docs.json");
                if (File.Exists(candidate))
                {
                    return candidate;
                }
                dir = Directory.GetParent(dir)?.FullName;
            }
            throw new DirectoryNotFoundException("Could not locate help-docs.vi.json");
        }

        [Fact]
        public void Embedded_Help_Json_Loads_All_Chapters_And_Handles_Invalid_Json()
        {
            HelpContentService service = HelpContentService.Parse(File.ReadAllText(FindHelpJsonPath()));
            Assert.Equal(11, service.Chapters.Count);

            HelpContentService fallback = HelpContentService.Parse("{not-valid-json");
            Assert.Empty(fallback.Chapters);
        }

        [Fact]
        public void Search_Is_Accent_Insensitive_Including_Vietnamese_D_Stroke()
        {
            HelpContentService service = HelpContentService.Parse(File.ReadAllText(FindHelpJsonPath()));

            var emptyResults = service.Search(string.Empty);
            Assert.Equal(11, emptyResults.Count);

            var dStrokeResults = service.Search("dang nhap");
            Assert.Contains(dStrokeResults, r => r.Chapter.Id == "login-connect");

            var dieuPhoiResults = service.Search("dieu phoi");
            Assert.Contains(dieuPhoiResults, r => r.Chapter.Id == "office-orders");

            var noResults = service.Search("khong-ton-tai-xyz-123");
            Assert.Empty(noResults);
        }

        [Fact]
        public void Every_Label_Quoted_In_The_Help_Is_A_Label_Of_The_App()
        {
            string help = FindHelpJsonPath();
            var labels = new HashSet<string>(XDocument.Load(Path.Combine(Path.GetDirectoryName(help)!, "Strings.resx"))
                .Descendants("data").Select(d => d.Element("value")!.Value));
            Assert.DoesNotContain(Quoted(HelpContentService.Parse(File.ReadAllText(help))), label => !labels.Contains(label));
        }

        private static IEnumerable<string> Quoted(HelpContentService help) => help.Chapters
            .SelectMany(c => c.Sections)
            .SelectMany(s => s.Bullets.Concat(new[] { s.Heading, s.Body }))
            .SelectMany(text => Regex.Matches(text, "'([^']+)'").Cast<Match>().Select(m => m.Groups[1].Value))
            .Distinct();

        [Fact]
        public void Every_label_quoted_in_the_web_help_is_shown_by_the_web_pages()
        {
            string help = FindHelpJsonPath();
            string resources = Path.GetDirectoryName(help)!;
            string pages = string.Join("\n", Directory.EnumerateFiles(Path.Combine(resources, "..", "WebUI"), "*.*", SearchOption.AllDirectories)
                .Where(f => f.EndsWith(".js", StringComparison.Ordinal) || f.EndsWith(".html", StringComparison.Ordinal)).Select(File.ReadAllText));
            var keys = new HashSet<string>(Regex.Matches(pages, "\"([A-Za-z0-9]+_\\w+)\"").Cast<Match>().Select(m => m.Groups[1].Value));
            var labels = new HashSet<string>(XDocument.Load(Path.Combine(resources, "Strings.resx"))
                .Descendants("data").Where(d => keys.Contains(d.Attribute("name")!.Value)).Select(d => d.Element("value")!.Value));

            Assert.DoesNotContain(Quoted(HelpContentService.Parse(File.ReadAllText(help)).WithoutWpfOnly()), label => !labels.Contains(label));
        }

        [Fact]
        public void Each_surface_reads_one_chapter_per_subject_and_none_of_the_other_surface()
        {
            HelpContentService all = HelpContentService.Parse(File.ReadAllText(FindHelpJsonPath()));
            HelpContentService web = all.WithoutWpfOnly();
            Assert.DoesNotContain(web.Chapters, c => c.WpfOnly);
            Assert.DoesNotContain(all.WithoutWebOnly().Chapters, c => c.WebOnly);
            Assert.Equal(new[] { "login-connect", "office-orders", "workshop-print", "reports-area", "shortcuts-troubleshoot", "catalog-admin", "system-access" }, web.Chapters.Select(c => c.Id));
        }

        [Fact]
        public void Wpf_help_leaves_out_the_chapters_on_web_screens_and_keeps_its_own_chapter_for_the_admin_tab()
        {
            HelpContentService wpf = HelpContentService.Parse(File.ReadAllText(FindHelpJsonPath())).WithoutWebOnly();
            Assert.Equal(new[] { "login-connect", "office-orders", "workshop-print", "reports-area", "shortcuts-troubleshoot" }, wpf.Chapters.Select(c => c.Id));
            Assert.Equal("office-orders", wpf.ResolveInitialChapterId("office-admin", "coordinator"));
        }

        [Theory]
        [InlineData("login", null, "login-connect")]
        [InlineData("settings", "manager", "login-connect")]
        [InlineData("office-orders", "coordinator", "office-orders")]
        [InlineData("office-admin", "manager", "catalog-admin")]
        [InlineData("office-system", "manager", "system-access")]
        [InlineData("office-reports", "manager", "reports-area")]
        [InlineData("workshop", "operator", "workshop-print")]
        [InlineData(null, "operator", "workshop-print")]
        [InlineData("unknown", "manager", "shortcuts-troubleshoot")]
        public void ResolveInitialChapterId_Maps_Screen_And_Role_To_Expected_Chapter(
            string? screenKey,
            string? roleCode,
            string expectedId)
        {
            HelpContentService service = HelpContentService.Parse(File.ReadAllText(FindHelpJsonPath()));
            Assert.Equal(expectedId, service.ResolveInitialChapterId(screenKey, roleCode));
        }
    }
}
