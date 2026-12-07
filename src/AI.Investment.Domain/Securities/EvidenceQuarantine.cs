using System.Collections.Frozen;

namespace AI.Investment.Domain.Securities;

/// <summary>
/// SEC-IDENTITY-REFRESH-AND-EVIDENCE-CLOSURE-1 §3: held documents no determination may use. These nine NYSE/ICE and Nasdaq
/// pages were fetched before their terms had been read. They stay in the evidence store untouched; their digest is refused
/// wherever evidence supports an identity, a classification, a listing, an issuer status, a venue name or a source capability.
/// </summary>
public static class EvidenceQuarantine
{
    /// <summary>The quarantined digests (declarations/reference/official-evidence-1.json, sources nyse-group and nasdaq-trader).</summary>
    public static IReadOnlySet<string> Digests { get; } = new[]
    {
        "65814eed8bbb5d2e111fa91915fcf67d84e6526f25fbccbebb49561a94f5ea56",
        "0567a58ed2a5ae68cb38195140137b8c9b171db68733c7b7819c2b08224a9833",
        "f30521bb53abd61d1c30f035fcbc020e678693ca19ff620bc0ae7fcfe73a0695",
        "6209525d0edfc97c3cf7ae5f0b1ca3e86e1c77817c5cc20066e8ebf629783bc6",
        "a61cf0f26a8d3ad69b98e10c731dde74c9628a00c4690807078b1d890cdb78c5",
        "80cb147bf327b6d3c3ca42adbec2024002a8c6104f73c29c98d551db65257d8e",
        "045046be0aa9b4a1851fdedfe5e82d18531e726a3c318bf1e6e8407fe2211ee1",
        "f0eeea2d957bf01835713ed443da5d043364c214c8b991034e3452fd0ec5876f",
        "bc5cf0de684fb0c4263f34bc891a4dda9392cb29a1e5bd5f9645f2a099774b29",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    public static bool Contains(string? sha256) => sha256 is not null && Digests.Contains(sha256);
}