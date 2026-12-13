using System.Collections.Immutable;
using Azure.Identity;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using PlanSync.Contracts;
using PlanSync.Modules.Decisions;
using PlanSync.Tests.Support;
using static PlanSync.Tests.Support.TestData;

namespace PlanSync.Tests;

/// <summary>
/// The Decisions module turns a model's SUGGESTIONS into facts C# can verify.
/// The analyzer tests are the most important ones of the project: they prove that a wrong model answer cannot become a change.
/// </summary>
public class DecisionTests
{
    private static readonly PlanDocumentSnapshot Plan = new(
        DriveId, ItemId, "v1",
        [
            new PlanField("beta-launch", "Beta launch", "November 3"),
            new PlanField("pilot-regions", "Pilot regions", "3"),
        ]);

    private static readonly ImmutableArray<ThreadMessage> Thread = Messages(
        Message("A0", "We need to move the beta launch to November 10. The pilot will also be limited to two regions.", 10, root: true),
        Message("A1", "Agreed. Let's update the plan before the team sync.", 5, author: Sam),
        Message("A2", "Cancel that change. We are keeping November 3 and three regions.", 2));

    private static DecisionCandidate Explicit(string field, string? value, params string[] sources)
        => new(field, value, [.. sources], DecisionStatus.Explicit);

    private static AnalysisResult Analyze(params DecisionCandidate[] candidates)
        => DecisionAnalyzer.Analyze(Plan, Thread, candidates);

    // ---- Values ----------------------------------------------------------------------------------

    [Theory]
    [InlineData("November 3", ValueKind.Date)]
    [InlineData("3", ValueKind.Number)]
    [InlineData("three", ValueKind.Number)]
    [InlineData("Ready for review", ValueKind.Text)]
    internal void The_kind_of_a_field_comes_from_its_current_value(string current, ValueKind expected)
        => Assert.Equal(expected, PlanValues.KindOf(current));

    [Theory]
    [InlineData("November 10", "November 10")]
    [InlineData("Nov 10", "November 10")]
    [InlineData("10 November", "November 10")]
    [InlineData("nov. 10th", "November 10")]
    [InlineData("November 10, 2026", "November 10, 2026")]
    public void Dates_are_understood_in_several_spellings(string written, string expectedDisplay)
    {
        Assert.True(PlanValues.TryParse(ValueKind.Date, written, out PlanValue value));
        Assert.Equal(expectedDisplay, value.Display);
    }

    [Theory]
    [InlineData("November 31")] // no such day
    [InlineData("November")]
    [InlineData("next Friday")]
    [InlineData("two")]
    public void Anything_else_is_not_a_date(string written)
        => Assert.False(PlanValues.TryParse(ValueKind.Date, written, out _));

    [Theory]
    [InlineData("2", 2)]
    [InlineData("two", 2)]
    [InlineData("Twenty-one", 21)]
    [InlineData("forty", 40)]
    public void Numbers_in_digits_or_words_are_understood(string written, int expected)
    {
        Assert.True(PlanValues.TryParse(ValueKind.Number, written, out PlanValue value));
        Assert.Equal(new NumberValue(expected), value);
    }

    [Fact]
    public void A_date_with_no_year_matches_the_same_day_of_any_year()
    {
        PlanValues.TryParse(ValueKind.Date, "November 3", out PlanValue noYear);
        PlanValues.TryParse(ValueKind.Date, "November 3, 2025", out PlanValue year2025);
        PlanValues.TryParse(ValueKind.Date, "November 3, 2026", out PlanValue year2026);

        Assert.True(noYear.Matches(year2025));
        Assert.False(year2025.Matches(year2026));
    }

    [Fact]
    public void The_digits_of_a_date_are_not_counted_as_numbers()
    {
        IReadOnlyList<ValueMention> numbers = PlanValues.Numbers("Move to November 10 and use two regions");

        Assert.Equal([new NumberValue(2)], numbers.Select(n => n.Value));
    }

    // ---- DecisionAnalyzer: what gets through -----------------------------------------------------

    [Fact]
    public void A_verified_decision_becomes_a_change_with_its_evidence()
    {
        AnalysisResult result = Analyze(
            Explicit("Beta launch", "November 10", "A0", "A1"),
            Explicit("Pilot regions", "2", "A0", "A1"));

        // Only the message that states the value is a source; "Agreed" is a confirmation.
        Assert.Equal(["beta-launch", "pilot-regions"], result.Changes.Select(c => c.FieldKey));
        Assert.Equal(["November 3", "3"], result.Changes.Select(c => c.Current));
        Assert.Equal(["November 10", "2"], result.Changes.Select(c => c.Proposed));
        Assert.All(result.Changes, c =>
        {
            Assert.Equal(["A0"], c.SourceMessageIds.ToArray());
            Assert.Equal(["A1"], c.ConfirmationMessageIds.ToArray());
        });
        Assert.Empty(result.Rejections);
    }

    [Fact]
    public void Number_words_and_other_spellings_are_written_the_way_the_plan_writes_them()
    {
        AnalysisResult result = Analyze(Explicit("pilot regions", "two", "A0"), Explicit("BETA LAUNCH", "Nov 10", "A0"));

        Assert.Equal(["November 10", "2"], result.Changes.Select(c => c.Proposed)); // in the order of the plan table
    }

    [Fact]
    public void The_same_value_stated_twice_is_one_change_with_all_its_sources()
    {
        ImmutableArray<ThreadMessage> thread = Messages(
            Message("A0", "The beta launch moves to November 10.", 10, root: true),
            Message("A1", "To repeat: the beta launch is on Nov 10.", 5, author: Sam));

        AnalysisResult result = DecisionAnalyzer.Analyze(Plan, thread, [Explicit("Beta launch", "November 10", "A0"), Explicit("Beta launch", "Nov 10", "A1")]);

        PlanChange change = Assert.Single(result.Changes);
        Assert.Equal(["A0", "A1"], change.SourceMessageIds.ToArray());
    }

    // ---- DecisionAnalyzer: what is refused -------------------------------------------------------

    [Fact]
    public void Ambiguous_candidates_never_become_changes()
    {
        AnalysisResult result = Analyze(new DecisionCandidate("Beta launch", "November 10", ["A0"], DecisionStatus.Ambiguous));

        Assert.Empty(result.Changes);
        Assert.Empty(result.Rejections);
    }

    [Fact]
    public void A_value_the_model_made_up_is_rejected_because_no_source_contains_it()
    {
        AnalysisResult result = Analyze(Explicit("Beta launch", "November 30", "A0")); // A0 says November 10

        Assert.Empty(result.Changes);
        Assert.Equal([new Rejection(RejectionCode.ValueNotInSources, "beta-launch")], result.Rejections.ToArray());
    }

    [Fact]
    public void A_source_that_does_not_exist_is_rejected()
    {
        AnalysisResult result = Analyze(Explicit("Beta launch", "November 10", "A0", "Z9"));

        Assert.Empty(result.Changes);
        Assert.Equal([new Rejection(RejectionCode.InvalidSources, "beta-launch")], result.Rejections.ToArray());
    }

    [Fact]
    public void An_unknown_field_is_rejected()
    {
        AnalysisResult result = Analyze(Explicit("Team offsite", "November 20", "A0"));

        Assert.Empty(result.Changes);
        Assert.Equal(RejectionCode.UnknownField, Assert.Single(result.Rejections).Code);
    }

    [Theory]
    [InlineData("Beta launch", null)]
    [InlineData("Beta launch", "")]
    [InlineData("Beta launch", "two")] // a number in a date field
    [InlineData("Pilot regions", "November 10")] // a date in a number field
    public void A_value_of_the_wrong_kind_is_rejected(string field, string? value)
    {
        AnalysisResult result = Analyze(Explicit(field, value, "A0"));

        Assert.Empty(result.Changes);
        Assert.Equal(RejectionCode.ValueNotParsable, Assert.Single(result.Rejections).Code);
    }

    [Fact]
    public void A_value_equal_to_the_plan_is_not_a_change()
    {
        ImmutableArray<ThreadMessage> thread = Messages(Message("S0", "Confirming that the beta launch stays on Nov 3.", 5, root: true));

        AnalysisResult result = DecisionAnalyzer.Analyze(Plan, thread, [Explicit("Beta launch", "November 3", "S0")]);

        Assert.Empty(result.Changes);
        Assert.Empty(result.Rejections);
    }

    [Fact]
    public void No_year_is_ever_invented_for_a_plan_date_that_has_one()
    {
        PlanDocumentSnapshot withYear = Plan with { Fields = [new PlanField("beta-launch", "Beta launch", "November 3, 2025")] };

        AnalysisResult result = DecisionAnalyzer.Analyze(withYear, Thread, [Explicit("Beta launch", "November 10", "A0")]);

        Assert.Empty(result.Changes);
        Assert.Equal([new Rejection(RejectionCode.YearMissing, "beta-launch")], result.Rejections.ToArray());
    }

    // ---- DecisionAnalyzer: time and disagreement -------------------------------------------------

    [Fact]
    public void A_later_withdrawal_cancels_the_earlier_decision()
    {
        AnalysisResult result = Analyze(
            Explicit("Beta launch", "November 10", "A0", "A1"),
            new DecisionCandidate("Beta launch", null, ["A2"], DecisionStatus.Withdrawn));

        Assert.Empty(result.Changes);
        Assert.Equal(["beta-launch"], result.WithdrawnFieldKeys.ToArray());
    }

    [Fact]
    public void A_withdrawal_that_cites_only_the_decision_message_is_not_trusted_either_way()
    {
        // The model says "withdrawn" but cites the message that STATES the decision, not the one that cancels it.
        // We cannot tell which was meant, so the field is reported as conflicting (the agent stays quiet) and no change is made.
        AnalysisResult result = Analyze(
            Explicit("Beta launch", "November 10", "A0"),
            new DecisionCandidate("Beta launch", null, ["A0"], DecisionStatus.Withdrawn));

        Assert.Empty(result.Changes);
        Assert.Equal(["beta-launch"], result.ConflictingFieldKeys.ToArray());
    }

    [Fact]
    public void A_correction_in_one_message_still_wins_over_the_decision_it_replaces()
    {
        ImmutableArray<ThreadMessage> thread = Messages(
            Message("A0", "The beta launch moves to November 10.", 20, root: true),
            Message("A1", "Cancel that, the beta launch moves to November 12.", 10));

        AnalysisResult result = DecisionAnalyzer.Analyze(Plan, thread,
        [
            Explicit("Beta launch", "November 10", "A0"),
            new DecisionCandidate("Beta launch", null, ["A1"], DecisionStatus.Withdrawn),
            Explicit("Beta launch", "November 12", "A1"),
        ]);

        PlanChange change = Assert.Single(result.Changes);
        Assert.Equal("November 12", change.Proposed);
    }

    [Theory]
    [InlineData("We start on Nov 10 0000")]
    [InlineData("Nov 10 1500 attendees are expected")]
    [InlineData("Nov 10 9999")]
    public void A_number_next_to_a_date_is_only_a_year_when_it_looks_like_one(string text)
    {
        ValueMention mention = Assert.Single(PlanValues.Dates(text)); // and no exception for any digits

        Assert.Null(Assert.IsType<DateValue>(mention.Value).Year);
    }

    [Fact]
    public void A_text_value_must_appear_as_whole_words_in_a_source()
    {
        PlanDocumentSnapshot textPlan = Plan with { Fields = [new PlanField("status", "Status", "Draft")] };
        ImmutableArray<ThreadMessage> thread = Messages(Message("A0", "Nobody knows what stops the review.", 10, root: true));

        AnalysisResult result = DecisionAnalyzer.Analyze(textPlan, thread, [Explicit("Status", "ops", "A0")]);

        Assert.Empty(result.Changes);
        Assert.Equal([new Rejection(RejectionCode.ValueNotInSources, "status")], result.Rejections.ToArray());
    }

    [Fact]
    public void A_text_value_written_as_whole_words_is_accepted_whatever_its_case()
    {
        PlanDocumentSnapshot textPlan = Plan with { Fields = [new PlanField("status", "Status", "Draft")] };
        ImmutableArray<ThreadMessage> thread = Messages(Message("A0", "The status is now ready for review, final.", 10, root: true));

        AnalysisResult result = DecisionAnalyzer.Analyze(textPlan, thread, [Explicit("Status", "Ready for review", "A0")]);

        Assert.Equal("Ready for review", Assert.Single(result.Changes).Proposed);
    }

    [Fact]
    public void Dates_that_differ_by_year_are_a_conflict_whatever_the_order_of_the_messages()
    {
        PlanDocumentSnapshot yearPlan = Plan with { Fields = [new PlanField("beta-launch", "Beta launch", "November 3, 2025")] };
        DecisionCandidate yearless = Explicit("Beta launch", "November 10", "A0");
        DecisionCandidate in2025 = Explicit("Beta launch", "November 10, 2025", "A1");
        DecisionCandidate in2026 = Explicit("Beta launch", "November 10, 2026", "A2");
        ImmutableArray<ThreadMessage> thread = Messages(
            Message("A0", "Beta launch: November 10.", 30, root: true),
            Message("A1", "Beta launch: November 10, 2025.", 20),
            Message("A2", "Beta launch: November 10, 2026.", 10));

        foreach (DecisionCandidate[] order in new[] { new[] { yearless, in2025, in2026 }, new[] { in2025, in2026, yearless }, new[] { in2026, yearless, in2025 } })
        {
            AnalysisResult result = DecisionAnalyzer.Analyze(yearPlan, thread, order);

            Assert.Empty(result.Changes);
            Assert.Equal(["beta-launch"], result.ConflictingFieldKeys.ToArray());
        }
    }

    [Fact]
    public void A_yearless_and_a_dated_statement_of_the_same_day_agree_and_keep_the_year_somebody_wrote()
    {
        PlanDocumentSnapshot yearPlan = Plan with { Fields = [new PlanField("beta-launch", "Beta launch", "November 3, 2025")] };
        ImmutableArray<ThreadMessage> thread = Messages(
            Message("A0", "Beta launch: November 10.", 20, root: true),
            Message("A1", "Yes, November 10, 2025.", 10));

        AnalysisResult result = DecisionAnalyzer.Analyze(yearPlan, thread,
            [Explicit("Beta launch", "November 10", "A0"), Explicit("Beta launch", "November 10, 2025", "A1")]);

        Assert.Equal("November 10, 2025", Assert.Single(result.Changes).Proposed);
    }

    [Fact]
    public void A_decision_restated_after_a_withdrawal_counts_again()
    {
        ImmutableArray<ThreadMessage> thread = Messages(
            Message("A0", "The beta launch moves to November 10.", 20, root: true),
            Message("A1", "Cancel that change.", 15),
            Message("A2", "On reflection, the beta launch moves to November 10 after all.", 10));

        AnalysisResult result = DecisionAnalyzer.Analyze(Plan, thread,
        [
            Explicit("Beta launch", "November 10", "A0"),
            new DecisionCandidate("Beta launch", null, ["A1"], DecisionStatus.Withdrawn),
            Explicit("Beta launch", "November 10", "A2"),
        ]);

        PlanChange change = Assert.Single(result.Changes);
        Assert.Equal(["A2"], change.SourceMessageIds.ToArray());
        Assert.Empty(result.WithdrawnFieldKeys);
    }

    [Fact]
    public void Two_different_explicit_values_are_a_conflict_not_a_change()
    {
        ImmutableArray<ThreadMessage> thread = Messages(
            Message("X0", "The beta launch moves to November 10.", 10, root: true),
            Message("X1", "No, it moves to November 17.", 5, author: Sam));

        AnalysisResult result = DecisionAnalyzer.Analyze(Plan, thread, [Explicit("Beta launch", "November 10", "X0"), Explicit("Beta launch", "November 17", "X1")]);

        Assert.Empty(result.Changes);
        Assert.Equal(["beta-launch"], result.ConflictingFieldKeys.ToArray());
    }

    // ---- ChangeSetKey ----------------------------------------------------------------------------

    [Fact]
    public void The_change_set_key_depends_on_values_and_version_but_not_on_order_or_evidence()
    {
        PlanChange a = new("beta-launch", "Beta launch", "November 3", "November 10", ["A0"], []);
        PlanChange b = new("pilot-regions", "Pilot regions", "3", "2", ["A0"], ["A1"]);
        PlanChange bOtherEvidence = b with { SourceMessageIds = ["A7"], ConfirmationMessageIds = [] };

        string key = ChangeSetKey.Compute("v1", [a, b]);

        Assert.Equal(key, ChangeSetKey.Compute("v1", [b, a]));
        Assert.Equal(key, ChangeSetKey.Compute("v1", [a, bOtherEvidence]));
        Assert.NotEqual(key, ChangeSetKey.Compute("v2", [a, b]));
        Assert.NotEqual(key, ChangeSetKey.Compute("v1", [a, b with { Proposed = "1" }]));
    }

    // ---- RuleBasedExtractor (the offline stand-in) -----------------------------------------------

    private static ImmutableArray<DecisionCandidate> Extract(params ThreadMessage[] messages)
    {
        ExtractionRequest request = new(
            ["Beta launch", "Pilot regions"],
            [.. messages.Select((m, i) => new ExtractionMessage(m.Id, $"participant-{i + 1}", m.Text))]);

        return new RuleBasedExtractor().ExtractAsync(request, CancellationToken.None).GetAwaiter().GetResult().Candidates;
    }

    [Fact]
    public void The_stand_in_finds_two_decisions_and_cites_the_confirmation()
    {
        ImmutableArray<DecisionCandidate> candidates = Extract(Thread[0], Thread[1]);

        Assert.Equal(["Beta launch", "Pilot regions"], candidates.Select(c => c.Field));
        Assert.Equal(["November 10", "2"], candidates.Select(c => c.ProposedValue));
        Assert.All(candidates, c =>
        {
            Assert.Equal(DecisionStatus.Explicit, c.Status);
            Assert.Equal(["A0", "A1"], c.SourceMessageIds.ToArray()); // the statement, then "Agreed"
        });
    }

    [Theory]
    [InlineData("Should we move the beta launch to November 10?")]
    [InlineData("What if we limited the pilot to two regions?")]
    [InlineData("If legal approves, we could move the beta launch to November 10.")]
    public void The_stand_in_marks_questions_and_conditionals_as_ambiguous(string text)
        => Assert.All(Extract(Message("Q0", text, 5, root: true)), c => Assert.Equal(DecisionStatus.Ambiguous, c.Status));

    [Theory]
    [InlineData("I finished the beta test plan and shared it with QA this morning.")]
    [InlineData("We decided to move the team offsite to November 20.")]
    [InlineData("FYI the vendor brochure says: \"pilot limited to two regions\". That is their own pilot, not ours.")]
    public void The_stand_in_ignores_status_updates_unknown_fields_and_quotations(string text)
        => Assert.Empty(Extract(Message("N0", text, 5, root: true)));

    [Fact]
    public void The_stand_in_turns_a_cancellation_into_withdrawals()
    {
        ImmutableArray<DecisionCandidate> candidates = Extract(Thread[0], Thread[1], Thread[2]);

        Assert.Equal(
            [("Beta launch", DecisionStatus.Withdrawn), ("Pilot regions", DecisionStatus.Withdrawn)],
            candidates.Where(c => c.Status == DecisionStatus.Withdrawn).Select(c => (c.Field, c.Status)));
    }

    [Fact]
    public async Task The_stand_in_costs_no_model_call()
    {
        ExtractionResult result = await new RuleBasedExtractor().ExtractAsync(new ExtractionRequest(["Beta launch"], []), CancellationToken.None);

        Assert.Equal(ModelUsage.None, result.Usage);
    }

    // ---- Model contract and output ---------------------------------------------------------------

    [Fact]
    public void The_contract_is_loaded_from_the_benchmark_file_with_a_stable_fingerprint()
    {
        ExtractionContract fromBuild = ExtractionContract.LoadDefault();
        ExtractionContract fromSource = ExtractionContract.Parse(File.ReadAllText(WorkspaceRoot.Combine("benchmark", "extraction.json")));

        Assert.Equal("1.0.0", fromBuild.Version);
        Assert.Equal((0f, 1f, 600), (fromBuild.Temperature, fromBuild.TopP, fromBuild.MaxOutputTokens));
        Assert.Equal(fromSource.Fingerprint, fromBuild.Fingerprint);
        Assert.Matches("^[0-9a-f]{64}$", fromBuild.Fingerprint);
    }

    [Fact]
    public void Changing_the_instructions_changes_the_fingerprint()
    {
        string original = File.ReadAllText(WorkspaceRoot.Combine("benchmark", "extraction.json"));
        string edited = original.Replace("You extract decision CANDIDATES", "You extract decision candidates");

        Assert.NotEqual(ExtractionContract.Parse(original).Fingerprint, ExtractionContract.Parse(edited).Fingerprint);
    }

    [Fact]
    public void The_model_input_has_only_labels_and_the_authorized_messages_cut_to_the_limit()
    {
        ExtractionContract contract = ExtractionContract.LoadDefault();
        ExtractionRequest request = new(["Beta launch"], [new ExtractionMessage("A0", "participant-1", new string('x', 5000))]);

        string input = contract.BuildInput(request);

        using System.Text.Json.JsonDocument json = System.Text.Json.JsonDocument.Parse(input);
        Assert.Equal(["fields", "messages"], json.RootElement.EnumerateObject().Select(p => p.Name));
        Assert.Equal(contract.MaxCharactersPerMessage, json.RootElement.GetProperty("messages")[0].GetProperty("text").GetString()!.Length);
    }

    private const string ValidAnswer =
        """{"candidates":[{"field":"Beta launch","proposedValue":"November 10","sourceMessageIds":["A0","A1"],"status":"explicit"}]}""";

    [Fact]
    public void A_valid_answer_is_parsed()
    {
        DecisionCandidate candidate = Assert.Single(ModelOutputParser.Parse(ValidAnswer));

        Assert.Equal(("Beta launch", "November 10", DecisionStatus.Explicit), (candidate.Field, candidate.ProposedValue, candidate.Status));
        Assert.Equal(["A0", "A1"], candidate.SourceMessageIds.ToArray());
        Assert.Empty(ModelOutputParser.Parse("""{"candidates":[]}"""));
    }

    [Theory]
    [InlineData("not json at all")]
    [InlineData("""{"candidates":[],"extra":1}""")]
    [InlineData("""{"candidates":[{"field":"Beta launch","proposedValue":"1","sourceMessageIds":["A0"],"status":"maybe"}]}""")]
    [InlineData("""{"candidates":[{"field":"Beta launch","proposedValue":"1","sourceMessageIds":[],"status":"explicit"}]}""")]
    [InlineData("""{"candidates":[{"field":"Beta launch","proposedValue":5,"sourceMessageIds":["A0"],"status":"explicit"}]}""")]
    [InlineData("""{"candidates":[{"field":"Beta launch","sourceMessageIds":["A0"],"status":"explicit"}]}""")]
    [InlineData("""{"candidates":[{"field":"Beta launch","proposedValue":"1","sourceMessageIds":["A0"],"status":"explicit","note":"hi"}]}""")]
    [InlineData("""[]""")]
    public void Any_answer_that_departs_from_the_contract_is_refused(string answer)
    {
        ExtractionFailedException error = Assert.Throws<ExtractionFailedException>(() => ModelOutputParser.Parse(answer));

        Assert.DoesNotContain("candidates", error.Message); // the untrusted answer is never echoed
    }

    // ---- MafDecisionExtractor (Agent Framework) with a fake chat client --------------------------

    private static (MafDecisionExtractor Extractor, FakeChatClient Client) NewMafExtractor(Func<string> answer)
    {
        ExtractionContract contract = ExtractionContract.LoadDefault();
        FakeChatClient client = new(answer);
        return (new MafDecisionExtractor(MafDecisionExtractor.CreateAgent(client, contract), contract), client);
    }

    private static readonly ExtractionRequest SampleRequest = new(
        ["Beta launch", "Pilot regions"],
        [new ExtractionMessage("A0", "participant-1", "We need to move the beta launch to November 10.")]);

    [Fact]
    public async Task The_maf_extractor_sends_the_contract_and_returns_verified_candidates_with_usage()
    {
        (MafDecisionExtractor extractor, FakeChatClient client) = NewMafExtractor(() => ValidAnswer);

        ExtractionResult result = await extractor.ExtractAsync(SampleRequest, CancellationToken.None);

        Assert.Equal("Beta launch", Assert.Single(result.Candidates).Field);
        Assert.Equal(new ModelUsage(1, 120, 30), result.Usage);

        // What the model received: the contract's instructions, then the labels and messages as data.
        ChatOptions options = Assert.Single(client.Options)!;
        ExtractionContract contract = ExtractionContract.LoadDefault();
        string sent = string.Join("\n", Assert.Single(client.Requests).Select(m => m.Text));
        Assert.Contains(contract.Instructions, $"{options.Instructions}\n{sent}");
        Assert.Contains("participant-1", sent);
        Assert.Contains("Pilot regions", sent);
        Assert.Equal((0f, 1f, 600), (options.Temperature, options.TopP, options.MaxOutputTokens));
        Assert.NotNull(options.ResponseFormat as ChatResponseFormatJson);
    }

    [Fact]
    public async Task The_maf_extractor_is_given_no_tools_and_no_memory_of_other_threads()
    {
        (MafDecisionExtractor extractor, FakeChatClient client) = NewMafExtractor(() => ValidAnswer);

        await extractor.ExtractAsync(SampleRequest, CancellationToken.None);
        await extractor.ExtractAsync(SampleRequest, CancellationToken.None);

        Assert.All(client.Options, o => Assert.True(o!.Tools is null or { Count: 0 }));
        // The second call carries exactly as many messages as the first: no conversation is carried over.
        Assert.Equal(client.Requests[0].Count, client.Requests[1].Count);
    }

    [Fact]
    public async Task An_invalid_model_answer_makes_the_extraction_fail()
    {
        (MafDecisionExtractor extractor, _) = NewMafExtractor(() => "Sure! The beta launch moves to November 10.");

        await Assert.ThrowsAsync<ExtractionFailedException>(() => extractor.ExtractAsync(SampleRequest, CancellationToken.None));
    }

    [Fact]
    public async Task A_failing_model_call_makes_the_extraction_fail_without_leaking_the_error_text()
    {
        (MafDecisionExtractor extractor, _) = NewMafExtractor(() => throw new HttpRequestException("secret-endpoint.example"));

        ExtractionFailedException error = await Assert.ThrowsAsync<ExtractionFailedException>(
            () => extractor.ExtractAsync(SampleRequest, CancellationToken.None));

        Assert.DoesNotContain("secret-endpoint", error.Message);
    }

    // ---- FoundryAgentFactory: the only door to a real model --------------------------------------

    [Fact]
    public void The_foundry_factory_refuses_unless_live_calls_are_enabled_and_configured()
    {
        ExtractionContract contract = ExtractionContract.LoadDefault();
        DefaultAzureCredential credential = new(); // never asked for a token in this test

        PlanSyncOptions disabled = new() { Model = { ProjectEndpoint = "https://example.test/", Deployment = "d" } };
        PlanSyncOptions noEndpoint = new() { LiveModelEnabled = true, Model = { Deployment = "d" } };
        PlanSyncOptions notHttps = new() { LiveModelEnabled = true, Model = { ProjectEndpoint = "http://example.test/", Deployment = "d" } };
        PlanSyncOptions noDeployment = new() { LiveModelEnabled = true, Model = { ProjectEndpoint = "https://example.test/" } };

        Assert.All(
            new[] { disabled, noEndpoint, notHttps, noDeployment },
            options => Assert.Throws<InvalidOperationException>(() => FoundryAgentFactory.Create(options, contract, credential)));

        // The API-key path has the same guards, and refuses an empty key.
        PlanSyncOptions ready = new() { LiveModelEnabled = true, Model = { ProjectEndpoint = "https://example.test/", Deployment = "d" } };
        Assert.All(
            new[] { disabled, noEndpoint, notHttps, noDeployment },
            options => Assert.Throws<InvalidOperationException>(() => FoundryAgentFactory.CreateWithApiKey(options, contract, "key")));
        Assert.Throws<InvalidOperationException>(() => FoundryAgentFactory.CreateWithApiKey(ready, contract, " "));
    }
}
