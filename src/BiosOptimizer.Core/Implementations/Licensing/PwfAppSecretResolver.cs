#nullable enable
using System;
using System.Reflection;
using BiosOptimizer.IPC.Contracts;

namespace BiosOptimizer.Core.Implementations.Licensing
{
    /// <summary>
    /// Resolves the PWF Auth 64-character hexadecimal App Secret from process environment,
    /// Obfuscar-protected build-time codegen, or assembly metadata without ever hardcoding
    /// developer API keys or exposing secrets to JS/UI or diagnostics.
    /// </summary>
    internal static class PwfAppSecretResolver
    {
        public const string EnvironmentVariableName = "EO_PWFAUTH_APP_SECRET";
        public const string AssemblyMetadataKey = "EO_PwfAuthAppSecret";

        public static string? Resolve(string? explicitOverride = null) =>
            ResolveWithDiagnostic(explicitOverride, out _);

        public static string? ResolveWithDiagnostic(string? explicitOverride, out LicenseErrorInfo? error)
        {
            error = null;
            bool sawMalformed = false;
            bool sawDeveloperKey = false;

            void InspectInvalidCandidate(string? candidate)
            {
                if (string.IsNullOrWhiteSpace(candidate))
                    return;

                sawMalformed = true;
                if (candidate.Trim().StartsWith("pwf_", StringComparison.OrdinalIgnoreCase))
                    sawDeveloperKey = true;
            }

            if (explicitOverride != null)
            {
                if (IsValidAppSecret(explicitOverride))
                    return explicitOverride.Trim();
                InspectInvalidCandidate(explicitOverride);
            }

            string? envSecret = Environment.GetEnvironmentVariable(EnvironmentVariableName);
            if (IsValidAppSecret(envSecret))
                return envSecret!.Trim();
            InspectInvalidCandidate(envSecret);

            string? embedded = PwfEmbeddedSecret.Get();
            if (IsValidAppSecret(embedded))
                return embedded!.Trim();
            InspectInvalidCandidate(embedded);

            foreach (var asm in new[] { Assembly.GetEntryAssembly(), typeof(PwfAppSecretResolver).Assembly })
            {
                if (asm == null) continue;
                foreach (var attr in asm.GetCustomAttributes<AssemblyMetadataAttribute>())
                {
                    if (string.Equals(attr.Key, AssemblyMetadataKey, StringComparison.OrdinalIgnoreCase))
                    {
                        if (IsValidAppSecret(attr.Value))
                            return attr.Value!.Trim();
                        InspectInvalidCandidate(attr.Value);
                    }
                }
            }

            if (sawMalformed)
            {
                error = new LicenseErrorInfo
                {
                    Code = "APP_SECRET_INVALID",
                    Message = sawDeveloperKey
                        ? "PWF Auth configuration rejected: a Developer API key cannot be used as the desktop App Secret."
                        : "PWF Auth App Secret configuration is malformed (expected a 64-character hexadecimal App Secret)."
                };
            }
            else
            {
                error = new LicenseErrorInfo
                {
                    Code = "APP_SECRET_NOT_CONFIGURED",
                    Message = "PWF Auth App Secret is not configured for this build."
                };
            }

            return null;
        }

        public static bool IsValidAppSecret(string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return false;

            string trimmed = value.Trim();
            if (trimmed.Length != 64)
                return false;

            foreach (char c in trimmed)
            {
                bool isHex = (c >= '0' && c <= '9') ||
                             (c >= 'a' && c <= 'f') ||
                             (c >= 'A' && c <= 'F');
                if (!isHex) return false;
            }

            return true;
        }
    }
}
