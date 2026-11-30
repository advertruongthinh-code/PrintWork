using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace PrintWork.Deployer.Core.Contracts
{
    public enum PermissionSubject
    {
        DesignStaff,
        OfficeStaff,
        WorkshopOperator,
        ServerAccount,
    }

    public enum PermissionFolder
    {
        XuatFile,
        SanXuat,
        DataAndBackup,
    }

    public enum ResultSource
    {
        /// <summary>A real read or write probe run by the server account in a temporary container.</summary>
        Tested,

        /// <summary>Calculated from share and ACL lines (inheritance, deny wins, nested groups): a warning only.</summary>
        Computed,
    }

    public sealed class MatrixCell
    {
        public MatrixCell(PermissionSubject subject, PermissionFolder folder, PermissionRights expected, ResultSource source,
            bool inferred, bool requireExpected = true)
        {
            Subject = subject;
            Folder = folder;
            Expected = expected;
            Required = requireExpected ? expected : PermissionRights.None;
            Source = source;
            Inferred = inferred;
        }

        public PermissionSubject Subject { get; }

        public PermissionFolder Folder { get; }

        public PermissionRights Expected { get; }
        public PermissionRights Required { get; }

        public ResultSource Source { get; }

        /// <summary>Marked (*) in the design: a guess not written in docs/domain.md, to be confirmed by the owner.</summary>
        public bool Inferred { get; }
    }

    /// <summary>The standard permission matrix of the design (section 3). Applying it is locked until the owner confirms it.</summary>
    public sealed class PermissionStandard
    {
        private PermissionStandard(IReadOnlyList<MatrixCell> cells)
        {
            Cells = cells;
        }

        public static PermissionStandard Default { get; } = new PermissionStandard(new[]
        {
            new MatrixCell(PermissionSubject.DesignStaff, PermissionFolder.XuatFile, PermissionRights.Read | PermissionRights.Write, ResultSource.Computed, false),
            new MatrixCell(PermissionSubject.DesignStaff, PermissionFolder.SanXuat, PermissionRights.Read, ResultSource.Computed, true, requireExpected: false),
            new MatrixCell(PermissionSubject.DesignStaff, PermissionFolder.DataAndBackup, PermissionRights.None, ResultSource.Computed, true),
            new MatrixCell(PermissionSubject.OfficeStaff, PermissionFolder.XuatFile, PermissionRights.Read, ResultSource.Computed, false),
            new MatrixCell(PermissionSubject.OfficeStaff, PermissionFolder.SanXuat, PermissionRights.Read, ResultSource.Computed, false),
            new MatrixCell(PermissionSubject.OfficeStaff, PermissionFolder.DataAndBackup, PermissionRights.None, ResultSource.Computed, true),
            new MatrixCell(PermissionSubject.WorkshopOperator, PermissionFolder.XuatFile, PermissionRights.None, ResultSource.Computed, true),
            new MatrixCell(PermissionSubject.WorkshopOperator, PermissionFolder.SanXuat, PermissionRights.Read, ResultSource.Computed, false),
            new MatrixCell(PermissionSubject.WorkshopOperator, PermissionFolder.DataAndBackup, PermissionRights.None, ResultSource.Computed, true),
            new MatrixCell(PermissionSubject.ServerAccount, PermissionFolder.XuatFile, PermissionRights.Read, ResultSource.Tested, false),
            new MatrixCell(PermissionSubject.ServerAccount, PermissionFolder.SanXuat, PermissionRights.Read | PermissionRights.Write, ResultSource.Tested, false),
            new MatrixCell(PermissionSubject.ServerAccount, PermissionFolder.DataAndBackup, PermissionRights.Read | PermissionRights.Write, ResultSource.Tested, false),
        });

        /// <summary>Builds a matrix from explicit cells (used by tests to prove that any change invalidates a confirmation).</summary>
        public static PermissionStandard Create(IEnumerable<MatrixCell> cells) => new PermissionStandard(cells.ToArray());

        public IReadOnlyList<MatrixCell> Cells { get; }

        public MatrixCell Cell(PermissionSubject subject, PermissionFolder folder) =>
            Cells.Single(c => c.Subject == subject && c.Folder == folder);

        public PermissionRights ExpectedFor(PermissionFolder folder, IEnumerable<PermissionSubject> subjects) =>
            subjects.Aggregate(PermissionRights.None, (rights, subject) => rights | Cell(subject, folder).Expected);

        public PermissionRights RequiredFor(PermissionFolder folder, IEnumerable<PermissionSubject> subjects) =>
            subjects.Aggregate(PermissionRights.None, (rights, subject) => rights | Cell(subject, folder).Required);

        /// <summary>Hash of the whole matrix: a confirmation only counts while the matrix is exactly the one that was confirmed.</summary>
        public string Hash()
        {
            var sb = new StringBuilder("PRINTWORK-PERMISSION-MATRIX/2\n");
            foreach (MatrixCell c in Cells.OrderBy(x => x.Subject).ThenBy(x => x.Folder))
            {
                sb.Append(c.Subject).Append('|').Append(c.Folder).Append('|').Append((int)c.Required).Append('|')
                    .Append((int)c.Expected).Append('|').Append(c.Source).Append('|').Append(c.Inferred ? 1 : 0).Append('\n');
            }

            using SHA256 sha = SHA256.Create();
            byte[] hash = sha.ComputeHash(new UTF8Encoding(false).GetBytes(sb.ToString()));
            var hex = new StringBuilder(hash.Length * 2);
            foreach (byte b in hash)
            {
                hex.Append(b.ToString("x2", System.Globalization.CultureInfo.InvariantCulture));
            }

            return hex.ToString();
        }
    }
}
