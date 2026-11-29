using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using PrintWork.Deployer.Core.Contracts;
using PrintWork.Deployer.Core.Services;
using Xunit;

namespace PrintWork.Deployer.Core.Tests
{
    public sealed class PermissionMatrixStoreTests
    {
        private const string Path = "/volume1/PrintWork/deploy-state/permission-matrix-confirmed.json";
        private readonly DateTime _now = new DateTime(2026, 11, 29, 3, 0, 0, DateTimeKind.Utc);

        private PermissionMatrixStore Store(FakeNas nas) => new PermissionMatrixStore(nas, nas, Path, 1026, 100, () => _now);

        [Fact]
        public async Task Nothing_is_confirmed_until_the_owner_confirms()
        {
            Assert.False(await Store(new FakeNas()).IsConfirmedAsync(PermissionStandard.Default, CancellationToken.None));
        }

        [Fact]
        public async Task A_confirmation_is_stored_with_the_matrix_hash_and_time_and_then_counts()
        {
            var nas = new FakeNas();
            await Store(nas).ConfirmAsync(PermissionStandard.Default, CancellationToken.None);
            Assert.Contains(PermissionStandard.Default.Hash(), nas.Files[Path], StringComparison.Ordinal);
            Assert.Contains("2026-11-29T03:00:00Z", nas.Files[Path], StringComparison.Ordinal);
            Assert.True(await Store(nas).IsConfirmedAsync(PermissionStandard.Default, CancellationToken.None));
        }

        [Theory]
        [InlineData("not json")]
        [InlineData("{}")]
        [InlineData("[]")]
        [InlineData("{ \"matrix_sha256\": 5, \"confirmed_utc\": \"2026-11-29T03:00:00Z\" }")]
        [InlineData("{ \"matrix_sha256\": \"abc\", \"confirmed_utc\": \"2026-11-29T03:00:00Z\" }")]
        [InlineData("{ \"matrix_sha256\": \"HASH\", \"confirmed_utc\": \"yesterday\" }")]
        [InlineData("{ \"matrix_sha256\": \"HASH\", \"matrix_sha256\": \"HASH\", \"confirmed_utc\": \"2026-11-29T03:00:00Z\" }")]
        public async Task A_damaged_or_foreign_confirmation_means_not_confirmed(string content)
        {
            var nas = new FakeNas();
            nas.Files[Path] = content.Replace("HASH", PermissionStandard.Default.Hash());
            Assert.False(await Store(nas).IsConfirmedAsync(PermissionStandard.Default, CancellationToken.None));
        }

        [Fact]
        public async Task A_hash_in_other_case_does_not_count()
        {
            var nas = new FakeNas();
            nas.Files[Path] = "{ \"matrix_sha256\": \"" + PermissionStandard.Default.Hash().ToUpperInvariant() + "\", \"confirmed_utc\": \"2026-11-29T03:00:00Z\" }";
            Assert.False(await Store(nas).IsConfirmedAsync(PermissionStandard.Default, CancellationToken.None));
        }

        [Fact]
        public async Task Changing_the_matrix_invalidates_an_earlier_confirmation()
        {
            var nas = new FakeNas();
            await Store(nas).ConfirmAsync(PermissionStandard.Default, CancellationToken.None);
            MatrixCell first = PermissionStandard.Default.Cells[0];
            var changed = PermissionStandard.Create(new[] { new MatrixCell(first.Subject, first.Folder, first.Expected, first.Source, !first.Inferred) }
                .Concat(PermissionStandard.Default.Cells.Skip(1)));
            Assert.False(await Store(nas).IsConfirmedAsync(changed, CancellationToken.None));
            Assert.True(await Store(nas).IsConfirmedAsync(PermissionStandard.Default, CancellationToken.None));
        }

        [Fact]
        public async Task A_read_failure_means_not_confirmed_but_a_cancel_still_propagates()
        {
            var nas = new FakeNas();
            await Store(nas).ConfirmAsync(PermissionStandard.Default, CancellationToken.None);
            nas.ReadFailure = new System.IO.IOException("gone");
            Assert.False(await Store(nas).IsConfirmedAsync(PermissionStandard.Default, CancellationToken.None));
            nas.ReadFailure = new OperationCanceledException();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Store(nas).IsConfirmedAsync(PermissionStandard.Default, CancellationToken.None));
        }
    }
}
