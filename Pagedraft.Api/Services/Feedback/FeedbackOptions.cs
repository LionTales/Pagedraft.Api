namespace Pagedraft.Api.Services.Feedback;

/// <summary>
/// The feedback feature's config surface (Show C2, d1 section (4)). One boolean today, in a
/// feature-named section with an <c>Enabled</c>-style leaf - the same shape as
/// <c>Ai:AnalysisRepair:Enabled</c> and <c>LanguageEngine:LanguageTool:Enabled</c>, rather than a bespoke
/// top-level key.
/// </summary>
public class FeedbackOptions
{
    public const string SectionName = "Feedback";

    /// <summary>
    /// WHETHER THE OWNER'S TRIAGE SURFACE EXISTS ON THIS DEPLOYMENT. Base <c>appsettings.json</c> ships
    /// <c>true</c>; <c>appsettings.Production.json</c> overrides it to <c>false</c>, because the triage
    /// view reads manuscript-bearing evidence and this app has no <c>[Authorize]</c> yet.
    /// Gated: <c>GET /api/feedback</c>, <c>GET /api/feedback/{id}</c> and <c>PATCH /api/feedback/{id}/status</c>,
    /// each a PLAIN <c>404</c> when false (what an unregistered route returns). NOT gated: <c>POST</c>
    /// (the widget keeps collecting) and <c>DELETE</c> (the voter's own row).
    /// The class default is <c>false</c> on purpose: a test that builds <c>new FeedbackOptions()</c>
    /// and forgot the flag gets the closed surface.
    /// </summary>
    public bool TriageEnabled { get; set; }
}
