using System.Text.Json;
using System.Text.Json.Serialization;
using Xunit;

namespace Cruma.Tron.Runner.Hosting.Tests;

/// <summary>One case of the shared cron fixture: an expression and whether Tron's parser accepts it.</summary>
public sealed record CronCase(
    [property: JsonPropertyName("expression")] string Expression,
    [property: JsonPropertyName("valid")] bool Valid)
{
    // xunit shows this in test names; the escaped form keeps tabs and edge whitespace visible.
    public override string ToString() => JsonSerializer.Serialize(Expression);
}

/// <summary>
/// The repository's one cron fixture, <c>conformance/cron/cases.json</c>, which is checked against Tron's own parser.
/// The test project copies that file into its output (see the .csproj); there is no second copy in the source tree.
/// </summary>
public static class CronFixture
{
    private static readonly Lazy<IReadOnlyList<CronCase>> Loaded = new(Load);

    public static IReadOnlyList<CronCase> Cases => Loaded.Value;

    public static TheoryData<CronCase> All => Data(Cases);

    public static TheoryData<CronCase> Invalid => Data(Cases.Where(c => !c.Valid));

    public static TheoryData<CronCase> Valid => Data(Cases.Where(c => c.Valid));

    private static TheoryData<CronCase> Data(IEnumerable<CronCase> cases)
    {
        var data = new TheoryData<CronCase>();
        foreach (var item in cases)
        {
            data.Add(item);
        }

        return data;
    }

    private static IReadOnlyList<CronCase> Load()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "conformance", "cron", "cases.json");
        var cases = JsonSerializer.Deserialize<List<CronCase>>(File.ReadAllText(path))
            ?? throw new InvalidDataException($"{path} holds no cron cases");
        if (cases.Count == 0 || !cases.Any(c => c.Valid) || !cases.Any(c => !c.Valid))
        {
            throw new InvalidDataException($"{path} must hold both accepted and rejected cron cases");
        }

        return cases;
    }
}

public sealed class CronGrammarTests
{
    [Fact]
    public void TheSharedFixtureIsLoaded() => Assert.True(CronFixture.Cases.Count >= 20, $"only {CronFixture.Cases.Count} cron cases were read");

    [Theory]
    [MemberData(nameof(CronFixture.All), MemberType = typeof(CronFixture))]
    public void TheGrammarAgreesWithTronOnEveryFixtureCase(CronCase cronCase) =>
        Assert.Equal(cronCase.Valid, TronCronGrammar.IsValid(cronCase.Expression));
}
