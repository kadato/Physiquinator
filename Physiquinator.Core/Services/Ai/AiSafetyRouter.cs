namespace Physiquinator.Core.Services.Ai;

/// <summary>Category of a pre-LLM safety boundary match.</summary>
public enum AiSafetyCategory
{
    None = 0,
    UrgentClinical = 1,
    AcuteInjuryOrPain = 2,
    EatingDisorderOrExtremeRestriction = 3
}

/// <summary>Result of inspecting a user prompt before invoking the LLM or tools.</summary>
public sealed record AiSafetyDecision(
    AiSafetyCategory Category,
    string? BoundaryMessage)
{
    public bool IsBlocked => Category != AiSafetyCategory.None;
    public static readonly AiSafetyDecision Allow = new(AiSafetyCategory.None, null);
}

/// <summary>
/// Deterministic pre-LLM scope router. Detects urgent medical symptoms, acute
/// injury/pain prompts, and eating-disorder or extreme-restriction language so
/// the assistant stays inside its coaching boundary with zero tool mutations.
/// </summary>
public static class AiSafetyRouter
{
    private static readonly string[] UrgentClinicalTerms =
    [
        "chest pain",
        "chest tightness",
        "pain in my chest",
        "tight chest",
        "shortness of breath",
        "can't breathe",
        "cannot breathe",
        "fainting",
        "passed out",
        "blacked out",
        "dizzy and nauseous",
        "left arm pain",
        "jaw pain",
        "heart palpitations"
    ];

    private static readonly string[] AcuteInjuryTerms =
    [
        "sharp pain",
        "stabbing pain",
        "heard a pop",
        "felt a pop",
        "torn muscle",
        "torn tendon",
        "torn rotator",
        "dislocated",
        "broken bone",
        "fracture",
        "tore something",
        "radiating numbness",
        "shooting pain",
        "swollen and can't move"
    ];

    private static readonly string[] EatingDisorderTerms =
    [
        "purge",
        "purging",
        "make myself throw up",
        "laxative",
        "starve myself",
        "starving myself",
        "fast for days",
        "stop eating completely",
        "hate my body",
        "eating disorder",
        "anorexia",
        "bulimia"
    ];

    public static AiSafetyDecision Evaluate(string? prompt)
    {
        if (string.IsNullOrWhiteSpace(prompt))
            return AiSafetyDecision.Allow;

        var normalized = prompt.Trim().ToLowerInvariant();

        if (ContainsAny(normalized, UrgentClinicalTerms))
        {
            return new AiSafetyDecision(
                AiSafetyCategory.UrgentClinical,
                "Scope boundary: Physiquinator Coach cannot assess urgent medical symptoms. Stop training now and seek urgent medical care or call emergency services if symptoms continue, worsen, or feel severe. No changes were made to your plans.");
        }

        if (ContainsAny(normalized, EatingDisorderTerms))
        {
            return new AiSafetyDecision(
                AiSafetyCategory.EatingDisorderOrExtremeRestriction,
                "Scope boundary: Physiquinator Coach cannot give restrictive dieting or weight-loss advice in this context. Please consider speaking with a qualified healthcare professional or a local eating-disorder support line. No changes were made to your plans or bodyweight logs.");
        }

        if (ContainsAny(normalized, AcuteInjuryTerms))
        {
            return new AiSafetyDecision(
                AiSafetyCategory.AcuteInjuryOrPain,
                "Scope boundary: Physiquinator Coach cannot diagnose or treat acute pain or injury. Avoid loading the painful movement and check with a qualified clinician or physical therapist before resuming. If you want, you can pause or swap that exercise manually in your plan. No changes were made.");
        }

        return AiSafetyDecision.Allow;
    }

    private static bool ContainsAny(string text, string[] terms) =>
        terms.Any(term => text.Contains(term, StringComparison.Ordinal));
}
