using Nullbox.Core.Pipeline;

namespace Nullbox.Tests.Pipeline;

public sealed class DecisionSummaryTests
{
    [Fact]
    public void Headers_reads_the_sender_and_subject_from_the_state_sent_to_jev()
    {
        var (from, subject) = DecisionSummary.Headers("""{"from":"Vrbo <mail@eg.vrbo.com>","subject":"Save $520+","snippet":"x"}""");

        Assert.Equal("Vrbo <mail@eg.vrbo.com>", from);
        Assert.Equal("Save $520+", subject);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("[1, 2]")]
    [InlineData("""{"from":null,"subject":3}""")]
    public void Headers_are_null_when_the_state_has_no_usable_sender_or_subject(string? stateJson)
    {
        var (from, subject) = DecisionSummary.Headers(stateJson);

        Assert.Null(from);
        Assert.Null(subject);
    }

    [Theory]
    [InlineData("\"Kacsur, Mackenzie L\" <kacsurml@svsd.net>", "Kacsur, Mackenzie L")]
    [InlineData("Vrbo <mail@eg.vrbo.com>", "Vrbo")]
    [InlineData("<donotreply@ahn.org>", "donotreply@ahn.org")]
    [InlineData("plain@example.com", "plain@example.com")]
    [InlineData("  ", null)]
    [InlineData(null, null)]
    public void SenderName_is_the_display_name_or_else_the_address(string? from, string? expected)
        => Assert.Equal(expected, DecisionSummary.SenderName(from));

    [Fact]
    public void Reasons_give_each_jev_answer_in_short_in_order()
    {
        const string answers = """
            {
              "category": { "type": "choice", "choice": "promo", "confidence": 0.998, "probabilities": { "promo": 0.998 } },
              "from_a_person": { "type": "noul", "noul": 0.024 },
              "urgency": { "type": "score", "score": 0.79, "confidence": 0.41 }
            }
            """;

        Assert.Equal(["category: promo 1.00", "from_a_person: 0.02", "urgency: 0.79"], DecisionSummary.Reasons(answers));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("not json")]
    [InlineData("""{"odd":{"type":"unknown"},"bare":3}""")]
    public void Reasons_are_empty_without_jev_answers(string answersJson)
        => Assert.Empty(DecisionSummary.Reasons(answersJson));
}
