using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace PrintWork.Core.Services
{
    public sealed class HelpDocumentCatalog
    {
        [JsonPropertyName("schema_version")]
        public int SchemaVersion { get; set; } = 1;

        [JsonPropertyName("chapters")]
        public List<HelpChapter> Chapters { get; set; } = new();
    }

    public sealed class HelpChapter
    {
        [JsonPropertyName("id")]
        public string Id { get; set; } = string.Empty;

        [JsonPropertyName("title")]
        public string Title { get; set; } = string.Empty;

        [JsonPropertyName("screens")]
        public List<string> Screens { get; set; } = new();

        [JsonPropertyName("roles")]
        public List<string> Roles { get; set; } = new();

        /// <summary>About a screen the WPF shells do not have, or have read-only.</summary>
        [JsonPropertyName("web_only")]
        public bool WebOnly { get; set; }

        /// <summary>Describes a WPF screen that looks or works differently on the Web; the Web has its own chapter under the same id.</summary>
        [JsonPropertyName("wpf_only")]
        public bool WpfOnly { get; set; }

        [JsonPropertyName("sections")]
        public List<HelpSection> Sections { get; set; } = new();
    }

    public sealed class HelpSection
    {
        [JsonPropertyName("heading")]
        public string Heading { get; set; } = string.Empty;

        [JsonPropertyName("body")]
        public string Body { get; set; } = string.Empty;

        [JsonPropertyName("bullets")]
        public List<string> Bullets { get; set; } = new();
    }

    public sealed class HelpSearchResult
    {
        public HelpChapter Chapter { get; }
        public IReadOnlyList<HelpSection> MatchingSections { get; }

        public HelpSearchResult(HelpChapter chapter, IReadOnlyList<HelpSection> matchingSections)
        {
            Chapter = chapter;
            MatchingSections = matchingSections;
        }
    }

    public sealed class HelpContentService
    {
        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            PropertyNameCaseInsensitive = true,
        };

        private readonly HelpDocumentCatalog _catalog;

        public HelpContentService(HelpDocumentCatalog catalog)
        {
            _catalog = catalog ?? new HelpDocumentCatalog();
            _catalog.Chapters ??= new List<HelpChapter>();
        }

        public IReadOnlyList<HelpChapter> Chapters => _catalog.Chapters;

        /// <summary>The help of the WPF shells.</summary>
        public HelpContentService WithoutWebOnly() =>
            new(new HelpDocumentCatalog { Chapters = _catalog.Chapters.Where(c => !c.WebOnly).ToList() });

        /// <summary>The help of the Web screens.</summary>
        public HelpContentService WithoutWpfOnly() =>
            new(new HelpDocumentCatalog { Chapters = _catalog.Chapters.Where(c => !c.WpfOnly).ToList() });

        public static HelpContentService Parse(string? json)
        {
            if (string.IsNullOrWhiteSpace(json))
            {
                return new HelpContentService(new HelpDocumentCatalog());
            }

            try
            {
                HelpDocumentCatalog? parsed = JsonSerializer.Deserialize<HelpDocumentCatalog>(json!, JsonOptions);
                return new HelpContentService(parsed ?? new HelpDocumentCatalog());
            }
            catch (JsonException)
            {
                return new HelpContentService(new HelpDocumentCatalog());
            }
        }

        public static string NormalizeVietnamese(string? input)
        {
            if (string.IsNullOrWhiteSpace(input))
            {
                return string.Empty;
            }

            string replaced = input!
                .Trim()
                .Replace('\u0111', 'd')
                .Replace('\u0110', 'D');
            string decomposed = replaced.Normalize(NormalizationForm.FormD);
            var sb = new StringBuilder(decomposed.Length);
            foreach (char c in decomposed)
            {
                if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark)
                {
                    sb.Append(char.ToLowerInvariant(c));
                }
            }

            return sb.ToString().Normalize(NormalizationForm.FormC);
        }

        public IReadOnlyList<HelpSearchResult> Search(string? query)
        {
            string normQuery = NormalizeVietnamese(query);
            var results = new List<HelpSearchResult>();

            foreach (HelpChapter chapter in _catalog.Chapters)
            {
                List<HelpSection> sections = chapter.Sections ?? new List<HelpSection>();
                if (normQuery.Length == 0)
                {
                    results.Add(new HelpSearchResult(chapter, sections));
                    continue;
                }

                bool titleMatch = NormalizeVietnamese(chapter.Title).Contains(normQuery);
                var matchedSections = new List<HelpSection>();
                foreach (HelpSection section in sections)
                {
                    if (SectionMatches(section, normQuery))
                    {
                        matchedSections.Add(section);
                    }
                }

                if (titleMatch && matchedSections.Count == 0)
                {
                    results.Add(new HelpSearchResult(chapter, sections));
                }
                else if (matchedSections.Count > 0)
                {
                    results.Add(new HelpSearchResult(chapter, matchedSections));
                }
            }

            return results;
        }

        public string ResolveInitialChapterId(string? screenKey, string? roleCode)
        {
            string screen = (screenKey ?? string.Empty).Trim().ToLowerInvariant();
            string role = (roleCode ?? string.Empty).Trim().ToLowerInvariant();

            if (screen is "login" or "settings")
            {
                return FindExistingOrDefault("login-connect");
            }
            if (screen is "office-reports")
            {
                return FindExistingOrDefault("reports-area");
            }
            if (screen is "office-admin" && _catalog.Chapters.Any(c => c.Id == "catalog-admin"))
            {
                return FindExistingOrDefault("catalog-admin");
            }
            if (screen is "office-system")
            {
                return FindExistingOrDefault("system-access");
            }
            if (screen is "office-orders" or "office-admin")
            {
                return FindExistingOrDefault("office-orders");
            }
            if (screen is "workshop" || role == "operator")
            {
                return FindExistingOrDefault("workshop-print");
            }

            return FindExistingOrDefault("shortcuts-troubleshoot");
        }

        private string FindExistingOrDefault(string preferredId)
        {
            if (_catalog.Chapters.Any(c => string.Equals(c.Id, preferredId, StringComparison.OrdinalIgnoreCase)))
            {
                return preferredId;
            }
            return _catalog.Chapters.FirstOrDefault()?.Id ?? string.Empty;
        }

        private static bool SectionMatches(HelpSection section, string normQuery)
        {
            if (NormalizeVietnamese(section.Heading).Contains(normQuery) ||
                NormalizeVietnamese(section.Body).Contains(normQuery))
            {
                return true;
            }

            if (section.Bullets is not null)
            {
                foreach (string bullet in section.Bullets)
                {
                    if (NormalizeVietnamese(bullet).Contains(normQuery))
                    {
                        return true;
                    }
                }
            }

            return false;
        }
    }
}
