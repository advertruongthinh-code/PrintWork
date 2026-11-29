using System;
using System.IO;
using PrintWork.Core.Services;
using Xunit;

namespace PrintWork.Core.Tests
{
    // The environment variable is process-wide, so these tests must not run in parallel with others.
    [CollectionDefinition("PRINTWORK_DATA_DIR", DisableParallelization = true)]
    public sealed class DataDirCollection
    {
    }

    [Collection("PRINTWORK_DATA_DIR")]
    public sealed class LocalConfigStoreDataDirTests
    {
        [Fact]
        public void ResolveBaseDirectory_Prefers_Explicit_Directory()
        {
            Assert.Equal(@"C:\explicit", LocalConfigStore.ResolveBaseDirectory(@"C:\explicit", @"C:\env"));
        }

        [Fact]
        public void ResolveBaseDirectory_Uses_Environment_Value_When_No_Explicit_Directory()
        {
            Assert.Equal(@"C:\env", LocalConfigStore.ResolveBaseDirectory(null, @"  C:\env  "));
            Assert.Equal(@"C:\env", LocalConfigStore.ResolveBaseDirectory("", @"C:\env"));
        }

        [Fact]
        public void ResolveBaseDirectory_Falls_Back_To_LocalAppData_When_Nothing_Is_Set()
        {
            string expected = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "PrintWork");
            Assert.Equal(expected, LocalConfigStore.ResolveBaseDirectory(null, null));
            Assert.Equal(expected, LocalConfigStore.ResolveBaseDirectory(" ", " "));
        }

        [Fact]
        public void ResolveBaseDirectory_Makes_Environment_Path_Absolute()
        {
            string resolved = LocalConfigStore.ResolveBaseDirectory(null, "rel-data");
            Assert.True(Path.IsPathRooted(resolved));
            Assert.Equal(Path.GetFullPath("rel-data"), resolved);
        }

        [Theory]
        [InlineData("bad|path")]
        [InlineData("bad<path>")]
        [InlineData("bad\u0001path")]
        public void ResolveBaseDirectory_Ignores_Invalid_Environment_Path(string value)
        {
            string expected = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "PrintWork");
            Assert.Equal(expected, LocalConfigStore.ResolveBaseDirectory(null, value));
        }

        [Fact]
        public void InstanceSuffix_Is_Empty_Without_Override_And_Distinct_Per_Folder()
        {
            Assert.Equal(string.Empty, LocalConfigStore.InstanceSuffix(null));
            Assert.Equal(string.Empty, LocalConfigStore.InstanceSuffix("  "));

            string a = LocalConfigStore.InstanceSuffix(@"C:\dev\A");
            string b = LocalConfigStore.InstanceSuffix(@"C:\dev\B");
            Assert.StartsWith("_", a, StringComparison.Ordinal);
            Assert.NotEqual(a, b);
            Assert.Equal(a, LocalConfigStore.InstanceSuffix(@"c:\DEV\a\"));

            // Invalid override or the default folder means the same data folder as a normal start.
            Assert.Equal(string.Empty, LocalConfigStore.InstanceSuffix("bad|path"));
            string normal = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PrintWork");
            Assert.Equal(string.Empty, LocalConfigStore.InstanceSuffix(normal));
        }

        [Fact]
        public void Parameterless_Constructor_Reads_Data_Dir_From_Environment()
        {
            string root = Path.Combine(Path.GetTempPath(), "pw-envdir-" + Guid.NewGuid().ToString("N"));
            string? previous = Environment.GetEnvironmentVariable(LocalConfigStore.DataDirEnvironmentVariable);
            try
            {
                Environment.SetEnvironmentVariable(LocalConfigStore.DataDirEnvironmentVariable, root);
                var store = new LocalConfigStore();
                Assert.Equal(root, store.BaseDirectory);
                Assert.Equal(Path.Combine(root, "logs"), store.LogsDirectory);
            }
            finally
            {
                Environment.SetEnvironmentVariable(LocalConfigStore.DataDirEnvironmentVariable, previous);
            }
        }

        [Fact]
        public void Logs_Are_Written_Under_The_Resolved_Directory()
        {
            string root = Path.Combine(Path.GetTempPath(), "pw-datadir-" + Guid.NewGuid().ToString("N"));
            try
            {
                var store = new LocalConfigStore(root);
                store.LogInfo("data dir override test");
                Assert.Equal(Path.Combine(root, "logs"), store.LogsDirectory);
                Assert.True(Directory.Exists(store.LogsDirectory));
                Assert.NotEmpty(Directory.GetFiles(store.LogsDirectory));
            }
            finally
            {
                if (Directory.Exists(root))
                {
                    Directory.Delete(root, true);
                }
            }
        }
    }
}
