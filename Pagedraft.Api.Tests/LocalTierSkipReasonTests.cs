using System.Collections.Generic;
using Pagedraft.Api.Tests.LanguageEngine;
using Xunit;

namespace Pagedraft.Api.Tests;

/// <summary>
/// DETERMINISTIC coverage of the dead-LOCAL skip decision of
/// <c>OutputQualityDiagnostic.MeasureDynamicTermRepair_LocalVsCloud</c>. No model, no GPU, no network.
/// A live LOCAL tier records the arm entries, never the bare name, so a skip keyed on the bare name would
/// report every successful run as Skipped.
/// </summary>
public class LocalTierSkipReasonTests
{
    [Fact]
    public void LocalBlocked_Skips_WithItsReason()
    {
        var reason = OutputQualityDiagnostic.LocalTierSkipReason(new (string, bool, string?)[]
        {
            ("LOCAL", true, "Ollama unreachable"),
            ("CLOUD", true, "SKIPPED (no key)"),
        });

        Assert.Equal("Ollama unreachable", reason);
    }

    [Fact]
    public void LocalArmsLive_CloudBlocked_DoesNotSkip()
    {
        var reason = OutputQualityDiagnostic.LocalTierSkipReason(new (string, bool, string?)[]
        {
            ("LOCAL/ARM A", false, null),
            ("LOCAL/ARM B", false, null),
            ("CLOUD", true, "SKIPPED (no key)"),
        });

        Assert.Null(reason);
    }

    [Fact]
    public void AllTiersLive_DoesNotSkip()
    {
        var reason = OutputQualityDiagnostic.LocalTierSkipReason(new (string, bool, string?)[]
        {
            ("LOCAL/ARM A", false, null),
            ("LOCAL/ARM B", false, null),
            ("CLOUD/ARM A", false, null),
            ("CLOUD/ARM B", false, null),
        });

        Assert.Null(reason);
    }
}
