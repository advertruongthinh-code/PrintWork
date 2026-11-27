using System;
using System.IO;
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
        public void Embedded_Help_Json_Loads_Five_Chapters_And_Handles_Invalid_Json()
        {
            HelpContentService service = HelpContentService.Parse(File.ReadAllText(FindHelpJsonPath()));
            Assert.Equal(5, service.Chapters.Count);

            HelpContentService fallback = HelpContentService.Parse("{not-valid-json");
            Assert.Empty(fallback.Chapters);
        }

        [Fact]
        public void Search_Is_Accent_Insensitive_Including_Vietnamese_D_Stroke()
        {
            HelpContentService service = HelpContentService.Parse(File.ReadAllText(FindHelpJsonPath()));

            var emptyResults = service.Search(string.Empty);
            Assert.Equal(5, emptyResults.Count);

            var dStrokeResults = service.Search("dang nhap");
            Assert.Contains(dStrokeResults, r => r.Chapter.Id == "login-connect");

            var dieuPhoiResults = service.Search("dieu phoi");
            Assert.Contains(dieuPhoiResults, r => r.Chapter.Id == "office-orders");

            var noResults = service.Search("khong-ton-tai-xyz-123");
            Assert.Empty(noResults);
        }

        [Theory]
        [InlineData("login", null, "login-connect")]
        [InlineData("settings", "manager", "login-connect")]
        [InlineData("office-orders", "coordinator", "office-orders")]
        [InlineData("office-admin", "manager", "office-orders")]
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
