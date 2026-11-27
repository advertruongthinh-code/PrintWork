using System.IO;
using System.Reflection;
using System.Text;
using PrintWork.Core.Services;

namespace PrintWork.Desktop.Services
{
    internal static class EmbeddedHelpLoader
    {
        private const string ResourceName = "PrintWork.Desktop.Resources.help-docs.json";
        private static HelpContentService? _cached;

        public static HelpContentService Load()
        {
            if (_cached is not null)
            {
                return _cached;
            }

            Assembly asm = typeof(EmbeddedHelpLoader).Assembly;
            using Stream? stream = asm.GetManifestResourceStream(ResourceName);
            if (stream is null)
            {
                _cached = HelpContentService.Parse(null);
                return _cached;
            }

            using var reader = new StreamReader(stream, Encoding.UTF8);
            _cached = HelpContentService.Parse(reader.ReadToEnd());
            return _cached;
        }
    }
}
