using System.Globalization;
using System.Text;

namespace PrintWork.Core.Filtering
{
    public static class VietnameseTextNormalizer
    {
        public static string Normalize(string? input)
        {
            if (string.IsNullOrEmpty(input))
            {
                return string.Empty;
            }

            string decomposed = input!.Normalize(NormalizationForm.FormD);
            var sb = new StringBuilder(decomposed.Length);
            foreach (char ch in decomposed)
            {
                if (CharUnicodeInfo.GetUnicodeCategory(ch) == UnicodeCategory.NonSpacingMark)
                {
                    continue;
                }

                if (ch == '\u0111' || ch == '\u0110')
                {
                    sb.Append('d');
                }
                else
                {
                    sb.Append(char.ToLowerInvariant(ch));
                }
            }

            return sb.ToString();
        }
    }
}
