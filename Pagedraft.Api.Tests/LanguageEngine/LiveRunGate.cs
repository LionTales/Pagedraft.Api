using System;
using Xunit;

namespace Pagedraft.Api.Tests.LanguageEngine;

/// <summary>
/// The opt-in every live test in this namespace checks first, before it probes a server or builds a router.
/// Without it the test reports Skipped with the variable's name, so a bare <c>dotnet test</c>, or a name
/// filter that happens to match a live method, never starts a GPU or cloud run on a machine where Ollama is
/// up or a cloud key is set. Run one on purpose:
///   $env:PAGEDRAFT_RUN_LIVE_MODEL = "1"; dotnet test --filter "FullyQualifiedName~ProofreadQuality_RunGoldCases"
///   $env:PAGEDRAFT_RUN_LIVE_DIAGNOSTICS = "1"; dotnet test --filter "FullyQualifiedName~MeasureDynamicTermRepair_LocalVsCloud"
/// Clear the variable afterwards (<c>Remove-Item Env:PAGEDRAFT_RUN_LIVE_MODEL</c>): it stays set for the rest
/// of the PowerShell session, and a later filter that matches a live test would start it.
/// A test that skips on the variable needs <c>[SkippableFact]</c>: in xUnit 2 a skip thrown from a plain
/// <c>[Fact]</c> reports Failed.
/// </summary>
internal static class LiveRunGate
{
    /// <summary>Opt-in for the <c>[Trait("Category", "LiveModel")]</c> tests: 1 or true.</summary>
    internal const string LiveModelEnvVar = "PAGEDRAFT_RUN_LIVE_MODEL";

    /// <summary>Opt-in for the <c>[Trait("Category", "LiveDiagnostic")]</c> tests: 1 or true.</summary>
    internal const string LiveDiagnosticsEnvVar = "PAGEDRAFT_RUN_LIVE_DIAGNOSTICS";

    internal static void SkipUnlessLiveModelOptIn() =>
        Skip.IfNot(IsSet(LiveModelEnvVar),
            $"Live-model test: it calls a local or cloud model. Set {LiveModelEnvVar}=1 to run it.");

    internal static void SkipUnlessLiveDiagnosticsOptIn() =>
        Skip.IfNot(IsSet(LiveDiagnosticsEnvVar),
            $"Live diagnostic: it calls a local or cloud model for minutes. Set {LiveDiagnosticsEnvVar}=1 to run it.");

    /// <summary>
    /// A defect in the run's own inputs (a gold that loads empty, a subset that matches nothing, a mistyped
    /// provider or file path) fails: once the opt-in says the test can run, only an absent environment
    /// (no server, no key, no artifact directory) may skip it.
    /// </summary>
    internal static void FailUnless(bool inputsAreUsable, string message)
    {
        if (!inputsAreUsable)
            Assert.Fail(message);
    }

    private static bool IsSet(string envVar)
    {
        var v = Environment.GetEnvironmentVariable(envVar);
        return string.Equals(v, "1", StringComparison.Ordinal)
            || string.Equals(v, "true", StringComparison.OrdinalIgnoreCase);
    }
}
