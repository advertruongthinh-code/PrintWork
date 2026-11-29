using System;
using System.Linq;
using System.Text.RegularExpressions;
using PrintWork.Deployer.Core.Contracts;

namespace PrintWork.Deployer.Remote.Commands
{
    /// <summary>Checks for every value that goes into a command line. A value is never trusted because the UI "should" have checked it.</summary>
    internal static class Arg
    {
        private static readonly Regex PathPattern = new Regex(@"\A/[A-Za-z0-9._@/-]*\z", RegexOptions.CultureInvariant);
        private static readonly Regex ImagePattern = new Regex(@"\A[a-z0-9][a-z0-9._/-]*:[A-Za-z0-9][A-Za-z0-9._-]*\z", RegexOptions.CultureInvariant);
        private static readonly Regex NamePattern = new Regex(@"\A[A-Za-z0-9][A-Za-z0-9._-]{0,127}\z", RegexOptions.CultureInvariant);

        public static string AbsolutePath(string? value, string what)
        {
            if (value is null || value.Length < 2 || !PathPattern.IsMatch(value) || value.Contains("//") || value.Split('/').Contains("..") || value.EndsWith("/", StringComparison.Ordinal))
            {
                throw Bad(what + " must be a clean absolute path");
            }

            return value;
        }

        public static string Image(string? value)
        {
            if (value is null || !ImagePattern.IsMatch(value))
            {
                throw Bad("image must be name:tag");
            }

            return value;
        }

        /// <summary>A container, share or similar short name.</summary>
        public static string Name(string? value, string what)
        {
            if (value is null || !NamePattern.IsMatch(value))
            {
                throw Bad(what + " is not a valid name");
            }

            return value;
        }

        /// <summary>Free text such as an AD account, group or DN: any characters except control characters, and never a leading dash (option injection).</summary>
        public static string Text(string? value, string what)
        {
            if (string.IsNullOrWhiteSpace(value) || value!.Length > 512 || value[0] == '-' || value.Any(char.IsControl))
            {
                throw Bad(what + " is not valid");
            }

            return value;
        }

        public static string Id(int value, string what)
        {
            if (value < 1 || value > 65535)
            {
                throw Bad(what + " out of range");
            }

            return value.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        private static DeployerException Bad(string message) => new DeployerException(DeployerErrorCode.ConfigInvalid, message);
    }
}
