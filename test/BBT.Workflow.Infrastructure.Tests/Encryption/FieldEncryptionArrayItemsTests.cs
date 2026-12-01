using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text.Json;
using BBT.Workflow.Authorization;
using BBT.Workflow.Encryption;
using BBT.Workflow.ExceptionHandling;
using BBT.Workflow.Instances;
using Microsoft.Extensions.Options;
using Shouldly;
using Xunit;

namespace BBT.Workflow.Infrastructure.Tests.Encryption;

/// <summary>
/// vnext#1261: <c>x-encryption</c> inside array items. Every pass of the protector — seal, open, hash, sanitize —
/// walks arrays; rules match by rule key (no positions), tokens are keyed by concrete path, and the cipher binds the
/// path with an empty array marker, so a token survives a reorder but not a move to another field.
/// </summary>
public sealed class FieldEncryptionArrayItemsTests
{
    private const string Schema = "flow_schema";
    private static readonly Guid Instance = Guid.Parse("33333333-3333-3333-3333-333333333333");

    // Rule keys, as the parser emits them for items: the array's path plus the field, no positions.
    private static readonly IReadOnlySet<string> Encrypt =
        new HashSet<string>(StringComparer.Ordinal) { "documents.ssn", "documents.pages.note", "grid.secret", "ids", "customer.email" };
    private static readonly IReadOnlyDictionary<string, string> Hash =
        new Dictionary<string, string>(StringComparer.Ordinal) { ["documents.ref"] = "sha256", ["codes"] = "sha256" };

    private const string Plain = """
        { "documents": [ { "ssn": "11111111110", "ref": "R-1", "title": "a", "pages": [ { "note": "n0" }, { "note": "n1" } ] },
                         { "ssn": "22222222220", "ref": "R-2", "title": "b", "pages": [] } ],
          "grid": [ [ { "secret": "s00" } ], [ { "secret": "s10" }, { "secret": "s11" } ] ],
          "ids": [ "id-0", "id-1" ],
          "codes": [ "c-0" ],
          "customer": { "email": "user@example.com" } }
        """;

    private static InstanceSecretMaterial NewSecret() =>
        new(RandomNumberGenerator.GetBytes(32), RandomNumberGenerator.GetBytes(32));

    private static (InstanceDataProtector Protector, InstanceSecretStore Store, InstanceSecretMaterial Secret) Create()
    {
        var store = new InstanceSecretStore(Options.Create(new SchemaEncryptionOptions()));
        var secret = NewSecret();
        store.Put(Schema, Instance, secret);
        return (new InstanceDataProtector(store), store, secret);
    }

    private static string? At(JsonData data, string path) => EncryptedValueFormat.StringAt(data.JsonElement, path);

    private static JsonData Seal(InstanceDataProtector protector, InstanceSecretMaterial secret, string json, InstanceDataView? head = null)
        => protector.Protect(Instance, protector.ApplyHashes(new JsonData(json), Hash, secret), Encrypt, head, secret).Stored;

    [Fact]
    public void EveryElement_IsSealed_AtEveryDepth_AndNothingElse()
    {
        var (protector, _, secret) = Create();

        var stored = Seal(protector, secret, Plain);

        foreach (var path in new[] { "documents[0].ssn", "documents[1].ssn", "documents[0].pages[0].note", "documents[0].pages[1].note",
                     "grid[0][0].secret", "grid[1][0].secret", "grid[1][1].secret", "ids[0]", "ids[1]", "customer.email" })
            At(stored, path)!.ShouldStartWith(EncryptedValueFormat.Prefix, customMessage: path);

        At(stored, "documents[0].title").ShouldBe("a");
        // As a JSON string value, quotes included: a token is random base64url, so a bare "n0" or "s11" can occur in one.
        foreach (var raw in new[] { "11111111110", "22222222220", "n0", "s11", "id-0", "user@example.com" })
            stored.Json.ShouldNotContain($"\"{raw}\"");
    }

    [Fact]
    public void EveryElement_OfAHashPath_IsHashed_AndADigestIsKept()
    {
        var (protector, _, secret) = Create();

        var hashed = protector.ApplyHashes(new JsonData(Plain), Hash, secret);

        At(hashed, "documents[0].ref").ShouldStartWith(EncryptedValueFormat.Sha256HashPrefix);
        At(hashed, "documents[1].ref").ShouldStartWith(EncryptedValueFormat.Sha256HashPrefix);
        At(hashed, "codes[0]").ShouldStartWith(EncryptedValueFormat.Sha256HashPrefix);
        protector.ApplyHashes(hashed, Hash, secret).ShouldBeSameAs(hashed);
    }

    [Fact]
    public void Open_RestoresEveryElement_AndKeysEachTokenByItsConcretePath()
    {
        var (protector, _, secret) = Create();
        var stored = Seal(protector, secret, Plain);

        var view = protector.UnprotectAsync(Schema, Instance, stored).GetAwaiter().GetResult();

        At(view.Plain, "documents[1].ssn").ShouldBe("22222222220");
        At(view.Plain, "documents[0].pages[1].note").ShouldBe("n1");
        At(view.Plain, "grid[1][1].secret").ShouldBe("s11");
        At(view.Plain, "ids[0]").ShouldBe("id-0");
        At(view.Plain, "customer.email").ShouldBe("user@example.com");
        view.Tokens["documents[1].ssn"].ShouldBe(At(stored, "documents[1].ssn"));
        view.Tokens["ids[1]"].ShouldBe(At(stored, "ids[1]"));
        view.Tokens.Count.ShouldBe(10);
        view.Undecryptable.ShouldBeEmpty();
    }

    [Fact]
    public void ATokenMovedToAnotherPositionOfItsArray_StillOpens()
    {
        var (protector, _, secret) = Create();
        var stored = Seal(protector, secret, Plain);
        var t0 = At(stored, "documents[0].ssn");
        var t1 = At(stored, "documents[1].ssn");

        var reordered = new JsonData($$"""{ "documents": [ { "ssn": "{{t1}}" }, { "ssn": "{{t0}}" } ] }""");
        var view = protector.UnprotectAsync(Schema, Instance, reordered).GetAwaiter().GetResult();

        At(view.Plain, "documents[0].ssn").ShouldBe("22222222220");
        At(view.Plain, "documents[1].ssn").ShouldBe("11111111110");
    }

    [Fact]
    public void ATokenMovedToAnotherField_DoesNotOpen()
    {
        var (protector, _, secret) = Create();
        var token = At(Seal(protector, secret, Plain), "documents[0].ssn");

        foreach (var moved in new[] { $$"""{ "ids": [ "{{token}}" ] }""", $$"""{ "customer": { "email": "{{token}}" } }""",
                     $$"""{ "documents": [ { "ref": "{{token}}" } ] }""" })
            protector.UnprotectAsync(Schema, Instance, new JsonData(moved)).GetAwaiter().GetResult().Undecryptable.ShouldHaveSingleItem();
    }

    [Fact]
    public void AnUnchangedElement_KeepsItsToken_AndAChangedOneGetsANewOne()
    {
        var (protector, _, secret) = Create();
        var stored = Seal(protector, secret, Plain);
        var head = protector.UnprotectAsync(Schema, Instance, stored).GetAwaiter().GetResult();

        var next = Seal(protector, secret, Plain.Replace("22222222220", "33333333330"), head);

        At(next, "documents[0].ssn").ShouldBe(At(stored, "documents[0].ssn"));
        At(next, "documents[1].ssn").ShouldNotBe(At(stored, "documents[1].ssn"));
    }

    [Fact]
    public void EqualPlaintextsInTwoElements_GetDifferentTokens()
    {
        // Carry-forward is by position, never by value: equal tokens would tell a non-exempt reader the values are equal.
        var (protector, _, secret) = Create();

        var stored = Seal(protector, secret, """{ "ids": [ "same", "same" ] }""");

        At(stored, "ids[0]").ShouldNotBe(At(stored, "ids[1]"));
    }

    [Fact]
    public void Protect_NeverSealsAToken()
    {
        var (protector, _, secret) = Create();

        Should.Throw<EncryptionKeyUnavailableException>(() =>
            protector.Protect(Instance, new JsonData("""{ "ids": [ "ENCRYPTED:AES256:i1:AAAA" ] }"""), Encrypt, null, secret));
    }

    // ── sanitize (the funnel's check, mappings included) ──────────────────────

    [Fact]
    public void Sanitize_AShiftedEcho_ComesBackAsTheHeadsPlaintext()
    {
        // A mapping that deletes the first document sends the second one's token back one position earlier.
        var (protector, _, secret) = Create();
        var stored = Seal(protector, secret, Plain);
        var head = protector.UnprotectAsync(Schema, Instance, stored).GetAwaiter().GetResult();
        var t1 = At(stored, "documents[1].ssn");

        var sanitized = protector.SanitizeDelta(Instance, new JsonData($$"""{ "documents": [ { "ssn": "{{t1}}" } ] }"""), stored, head, Hash);

        At(sanitized, "documents[0].ssn").ShouldBe("22222222220");
    }

    [Fact]
    public void Sanitize_AnEchoedDigestInAnArray_IsKept_AndAPlantedOneIsRefused()
    {
        var (protector, _, secret) = Create();
        var stored = Seal(protector, secret, Plain);
        var head = protector.UnprotectAsync(Schema, Instance, stored).GetAwaiter().GetResult();
        var digest = At(stored, "documents[1].ref");

        At(protector.SanitizeDelta(Instance, new JsonData($$"""{ "documents": [ { "ref": "{{digest}}" } ] }"""), stored, head, Hash),
            "documents[0].ref").ShouldBe(digest);

        var refused = Should.Throw<EncryptedValueReservedException>(() => protector.SanitizeDelta(
            Instance, new JsonData("""{ "documents": [ { "ref": "HASHED:SHA256:planted" } ] }"""), stored, head, Hash));
        refused.Message.ShouldContain("documents[0].ref");
    }

    [Fact]
    public void Sanitize_ADigestOutsideAHashPath_IsAnOrdinaryValue_InsideArraysToo()
    {
        var (protector, _, secret) = Create();
        var stored = Seal(protector, secret, Plain);

        var sanitized = protector.SanitizeDelta(Instance, new JsonData("""{ "documents": [ { "title": "HASHED:SHA256:copied" } ] }"""),
            stored, null, Hash);

        At(sanitized, "documents[0].title").ShouldBe("HASHED:SHA256:copied");
    }

    [Fact]
    public void Sanitize_ATokenFromAnotherField_OrForged_IsRefused()
    {
        var (protector, _, secret) = Create();
        var stored = Seal(protector, secret, Plain);
        var head = protector.UnprotectAsync(Schema, Instance, stored).GetAwaiter().GetResult();
        var email = At(stored, "customer.email");

        Should.Throw<EncryptedValueReservedException>(() => protector.SanitizeDelta(
            Instance, new JsonData($$"""{ "ids": [ "{{email}}" ] }"""), stored, head, Hash));
        Should.Throw<EncryptedValueReservedException>(() => protector.SanitizeDelta(
            Instance, new JsonData("""{ "documents": [ { "ssn": "ENCRYPTED:AES256:i1:FORGED" } ] }"""), stored, head, Hash));
    }

    [Fact]
    public void Sanitize_ACopiedEcho_IsAccepted_BecauseFlowCodeHasNoCap()
    {
        // The per-value cap is the request side's (EncryptedValueFormat.FindIntroducedToken): a delta comes from flow code,
        // which can read the plaintext anyway. Each copy opens to the same plaintext and is sealed again with its own token.
        var (protector, _, secret) = Create();
        var stored = Seal(protector, secret, Plain);
        var head = protector.UnprotectAsync(Schema, Instance, stored).GetAwaiter().GetResult();
        var t0 = At(stored, "documents[0].ssn");

        var sanitized = protector.SanitizeDelta(
            Instance, new JsonData($$"""{ "documents": [ { "ssn": "{{t0}}" }, { "ssn": "{{t0}}" } ] }"""), stored, head, Hash);

        At(sanitized, "documents[0].ssn").ShouldBe("11111111110");
        At(sanitized, "documents[1].ssn").ShouldBe("11111111110");
    }

    [Theory]
    [InlineData("customer.email")]
    [InlineData("a[b]")]
    [InlineData("x[0]")]
    public void ATokenSealedBeforeArraysWereWalked_StillOpens(string path)
    {
        // Built with the cipher directly, the way the protector sealed it before vnext#1261: the AAD is the dot path as it
        // is, brackets in a property name included. Outside every array the walkers still bind exactly that.
        var (protector, _, secret) = Create();
        var legacy = AesGcmFieldCipher.Encrypt(secret.EncryptionKey, Instance, path, "kept");
        var json = path == "customer.email"
            ? $$"""{ "customer": { "email": "{{legacy}}" } }"""
            : $$"""{ "{{path}}": "{{legacy}}" }""";

        var view = protector.UnprotectAsync(Schema, Instance, new JsonData(json)).GetAwaiter().GetResult();

        view.Undecryptable.ShouldBeEmpty();
        At(view.Plain, path).ShouldBe("kept");
        view.Tokens.Keys.ShouldBe([path]);
    }

    [Fact]
    public void APropertyWithBracketsInItsName_IsSealedAndOpenedInsideAnArray()
    {
        var (protector, _, secret) = Create();
        var rules = new HashSet<string>(StringComparer.Ordinal) { "rows.a[b]" };

        var stored = protector.Protect(Instance, new JsonData("""{ "rows": [ { "a[b]": "v0" }, { "a[b]": "v1" } ] }"""), rules, null, secret).Stored;
        var view = protector.UnprotectAsync(Schema, Instance, stored).GetAwaiter().GetResult();

        At(stored, "rows[1].a[b]")!.ShouldStartWith(EncryptedValueFormat.Prefix);
        At(view.Plain, "rows[1].a[b]").ShouldBe("v1");
        view.Undecryptable.ShouldBeEmpty();
    }

    [Fact]
    public void APathWithoutArrays_SealsAndOpensExactlyAsBefore()
    {
        // The binding of a path without arrays is the path itself: tokens sealed before this change keep opening.
        var (protector, _, secret) = Create();
        var stored = protector.Protect(Instance, new JsonData("""{ "customer": { "email": "x@y.z" } }"""), Encrypt, null, secret).Stored;

        var view = protector.UnprotectAsync(Schema, Instance, stored).GetAwaiter().GetResult();

        At(view.Plain, "customer.email").ShouldBe("x@y.z");
        view.Tokens.Keys.ShouldBe(["customer.email"]);
    }
}
