using System;
using System.IO;
using System.Text.Json;

namespace PrintWork.Deployer.Core.Tests
{
    internal static class TestSupport
    {
        public static JsonDocument LoadFixture(string fileName)
        {
            string path = Path.Combine(AppContext.BaseDirectory, "Fixtures", fileName);
            return JsonDocument.Parse(File.ReadAllText(path));
        }
    }
}
