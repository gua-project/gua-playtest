using System.Text.Json;
using Gua.Core;
using Gua.Runtime;
using Gua.Testing;

namespace Gua.Playtest.GuaIntegration;

public static class PackageCompatibility
{
    public const string PackageVersion = "1.5.5";
    public const string SourceCommit = "f2800d9167b0784383bda32759ee6103a55cbec0";

    /// <summary>Checks packaged native core, runtime and testing libraries. Does not attach, launch or operate a game.</summary>
    public static void CheckNative()
    {
        foreach (var name in new[] { "GUA_NATIVE_DIR", "GUA_RUNTIME_NATIVE_DIR", "GUA_TESTING_NATIVE_DIR" })
            if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable(name)))
                throw new InvalidOperationException("Native package overrides are unsupported.");
        NativePackageIdentity.ValidateDirectory(NativePackageIdentity.FindDirectory());
        using var coreBuild = JsonDocument.Parse(GuaBuildInfo.GetJson());
        NativePackageIdentity.ValidateBuild(coreBuild.RootElement);
        using var core = new GuaContext();
        var version = core.GetVersion();
        version.EnsureCompatible(protocolSchemaVersion: "2", abiVersion: 1);
        if (version.BuildId != SourceCommit) throw new InvalidOperationException("Native core package identity mismatch.");
        using var runtime = new GuaRuntime();
        using var runtimeBuild = JsonDocument.Parse(runtime.GetBuildInfoJson());
        NativePackageIdentity.ValidateBuild(runtimeBuild.RootElement);
        var runtimeVersion = GuaVersion.Parse(runtime.GetVersionJson());
        runtimeVersion.EnsureCompatible(protocolSchemaVersion: "2", abiVersion: 1);
        if (runtimeVersion.BuildId != SourceCommit) throw new InvalidOperationException("Native runtime package identity mismatch.");
        using var metadata = JsonDocument.Parse(GuaDistribution.ViewerMetadata);
        if (metadata.RootElement.GetProperty("sourceCommit").GetString() != SourceCommit)
            throw new InvalidOperationException("Embedded Viewer package identity mismatch.");
    }
}
