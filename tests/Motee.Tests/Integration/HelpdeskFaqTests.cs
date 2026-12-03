using Microsoft.Extensions.DependencyInjection;
using Motee.Application.Auth;
using Motee.Application.Helpdesk;
using Motee.Domain.Helpdesk;
using Motee.Tests.Alerts;

namespace Motee.Tests.Integration;

// Help desk FAQs: the answers that stop a ticket being raised.
//
// The two things worth pinning are the counters and the drafts. A view count that moves
// when somebody lists ten FAQs is not a view count, so reading one is its own call. And
// an unpublished answer is an answer somebody is still writing — publishing it by
// accident is the failure this guards against.
[Collection(PostgresCollection.Name)]
public class HelpdeskFaqTests(PostgresFixture fixture)
{
    private readonly MovableClock _clock = new(
        new DateTimeOffset(new DateTime(2026, 6, 30, 8, 0, 0, DateTimeKind.Utc)));

    private async Task<ServiceProvider> ArrangeAsync()
    {
        await fixture.ResetAsync();

        RegisterTenantResult registration = await fixture.RegisterAsync(new RegisterTenantRequest
        {
            FirstName = "Owner",
            LastName = "Okafor",
            Email = "owner@acme.com",
            CompanyName = "Acme Corporation",
            Password = "correct-horse",
            CountryCode = "GB",
        });

        Assert.True(registration.Succeeded, string.Join("; ", registration.Errors));

        ServiceProvider provider = fixture.BuildProvider(
            services => services.AddSingleton<TimeProvider>(_clock));

        provider.GetRequiredService<PostgresFixture.MutableTenant>().TenantId =
            registration.TenantId;

        return provider;
    }

    private static IHelpdeskService Helpdesk(ServiceProvider provider) =>
        provider.CreateScope().ServiceProvider.GetRequiredService<IHelpdeskService>();

    private static FaqRequest Faq(
        string question = "When is payday?",
        string answer = "The last working day of each month.",
        TicketCategory category = TicketCategory.Payroll,
        int sequence = 0,
        bool published = true) => new()
        {
            Question = question,
            Answer = answer,
            Category = category,
            Sequence = sequence,
            IsPublished = published,
        };

    // ── writing ─────────────────────────────────────────────────────────────

    [SkippableFact]
    public async Task AnFaqIsSavedAndListed()
    {
        ServiceProvider provider = await ArrangeAsync();

        FaqResult added = await Helpdesk(provider).SaveFaqAsync(null, Faq());

        Assert.True(added.Succeeded, added.Refusal.ToString());

        FaqDto listed = Assert.Single(await Helpdesk(provider).FaqsAsync());

        Assert.Equal("When is payday?", listed.Question);
        Assert.Equal(TicketCategory.Payroll, listed.Category);
        Assert.Equal(0, listed.Views);
        Assert.Equal(0, listed.HelpfulCount);
        Assert.False(listed.IsEffective);
    }

    [SkippableFact]
    public async Task AnFaqIsEditedInPlace()
    {
        ServiceProvider provider = await ArrangeAsync();

        Guid id = (await Helpdesk(provider).SaveFaqAsync(null, Faq())).Faq!.Id;

        FaqResult updated = await Helpdesk(provider).SaveFaqAsync(
            id, Faq(answer: "The 25th, or the Friday before if that is a weekend."));

        Assert.True(updated.Succeeded, updated.Refusal.ToString());
        Assert.StartsWith("The 25th", updated.Faq!.Answer, StringComparison.Ordinal);

        Assert.Single(await Helpdesk(provider).FaqsAsync());
    }

    // A question with no answer is what the help desk is for.
    [SkippableFact]
    public async Task AnFaqWithNoAnswerIsRefused()
    {
        ServiceProvider provider = await ArrangeAsync();

        FaqResult added = await Helpdesk(provider).SaveFaqAsync(null, Faq(answer: "   "));

        Assert.Equal(FaqRefusal.AnswerRequired, added.Refusal);
    }

    [SkippableFact]
    public async Task AnFaqWithNoQuestionIsRefused()
    {
        ServiceProvider provider = await ArrangeAsync();

        Assert.Equal(
            FaqRefusal.QuestionRequired,
            (await Helpdesk(provider).SaveFaqAsync(null, Faq(question: "  "))).Refusal);
    }

    // The same question twice in one category is two answers to it, and whichever the
    // screen reads first wins.
    [SkippableFact]
    public async Task TheSameQuestionTwiceInACategoryIsRefused()
    {
        ServiceProvider provider = await ArrangeAsync();

        Assert.True((await Helpdesk(provider).SaveFaqAsync(null, Faq())).Succeeded);

        FaqResult again = await Helpdesk(provider)
            .SaveFaqAsync(null, Faq(question: "when IS payday?"));

        Assert.Equal(FaqRefusal.DuplicateQuestion, again.Refusal);
    }

    // But the same question under a different category is a different question: "when
    // is payday" asked of Payroll and of Benefits have different answers.
    [SkippableFact]
    public async Task TheSameQuestionInAnotherCategoryIsAllowed()
    {
        ServiceProvider provider = await ArrangeAsync();

        Assert.True((await Helpdesk(provider).SaveFaqAsync(null, Faq())).Succeeded);

        FaqResult other = await Helpdesk(provider)
            .SaveFaqAsync(null, Faq(category: TicketCategory.Benefits));

        Assert.True(other.Succeeded, other.Refusal.ToString());
        Assert.Equal(2, (await Helpdesk(provider).FaqsAsync()).Count);
    }

    [SkippableFact]
    public async Task AQuestionLongerThanTheLimitIsRefused()
    {
        ServiceProvider provider = await ArrangeAsync();

        FaqResult added = await Helpdesk(provider).SaveFaqAsync(
            null, Faq(question: new string('x', HelpdeskFaqs.LongestQuestion + 1)));

        Assert.Equal(FaqRefusal.QuestionTooLong, added.Refusal);
    }

    // ── drafts ──────────────────────────────────────────────────────────────

    // An unpublished answer is one somebody is still writing. It stays out of the list
    // until asked for, which is what stops a half-written answer reaching the company.
    [SkippableFact]
    public async Task ADraftIsHiddenUnlessAskedFor()
    {
        ServiceProvider provider = await ArrangeAsync();

        await Helpdesk(provider).SaveFaqAsync(null, Faq(published: false));

        Assert.Empty(await Helpdesk(provider).FaqsAsync());
        Assert.Single(await Helpdesk(provider).FaqsAsync(includeDrafts: true));
    }

    // ── reading and counting ────────────────────────────────────────────────

    // Reading one counts as a view. Listing ten is not ten people reading them.
    [SkippableFact]
    public async Task ReadingAnFaqCountsAView()
    {
        ServiceProvider provider = await ArrangeAsync();

        Guid id = (await Helpdesk(provider).SaveFaqAsync(null, Faq())).Faq!.Id;

        Assert.Equal(1, (await Helpdesk(provider).ReadFaqAsync(id))!.Views);
        Assert.Equal(2, (await Helpdesk(provider).ReadFaqAsync(id))!.Views);
    }

    [SkippableFact]
    public async Task ListingFaqsDoesNotCountViews()
    {
        ServiceProvider provider = await ArrangeAsync();

        await Helpdesk(provider).SaveFaqAsync(null, Faq());

        await Helpdesk(provider).FaqsAsync();
        await Helpdesk(provider).FaqsAsync();

        Assert.Equal(0, Assert.Single(await Helpdesk(provider).FaqsAsync()).Views);
    }

    [SkippableFact]
    public async Task SayingAnFaqHelpedCountsIt()
    {
        ServiceProvider provider = await ArrangeAsync();

        Guid id = (await Helpdesk(provider).SaveFaqAsync(null, Faq())).Faq!.Id;

        FaqResult marked = await Helpdesk(provider).MarkFaqHelpfulAsync(id);

        Assert.True(marked.Succeeded, marked.Outcome.ToString());
        Assert.Equal(1, marked.Faq!.HelpfulCount);
    }

    // Effective means both halves: read often enough to matter, and said to help by
    // enough of the people who read it. Either alone misleads — an FAQ read a thousand
    // times and marked helpful twice is answering the wrong question.
    [SkippableFact]
    public async Task AnFaqIsEffectiveOnlyWhenBothCountsSupportIt()
    {
        ServiceProvider provider = await ArrangeAsync();

        Guid id = (await Helpdesk(provider).SaveFaqAsync(null, Faq())).Faq!.Id;

        for (int read = 0; read < 12; read++)
        {
            await Helpdesk(provider).ReadFaqAsync(id);
        }

        // Read plenty, barely helpful: not effective.
        FaqResult once = await Helpdesk(provider).MarkFaqHelpfulAsync(id);

        Assert.False(once.Faq!.IsEffective);

        for (int helped = 0; helped < 6; helped++)
        {
            await Helpdesk(provider).MarkFaqHelpfulAsync(id);
        }

        FaqDto listed = Assert.Single(await Helpdesk(provider).FaqsAsync());

        Assert.True(listed.IsEffective);
    }

    [SkippableFact]
    public async Task ReadingAnFaqThatDoesNotExistIsNull()
    {
        ServiceProvider provider = await ArrangeAsync();

        Assert.Null(await Helpdesk(provider).ReadFaqAsync(Guid.NewGuid()));
    }

    // ── ordering and filtering ──────────────────────────────────────────────

    // Ordered by sequence within a category, so the common questions come first rather
    // than the oldest.
    [SkippableFact]
    public async Task FaqsComeBackInTheirSetOrder()
    {
        ServiceProvider provider = await ArrangeAsync();

        await Helpdesk(provider).SaveFaqAsync(
            null, Faq(question: "Second question?", sequence: 2));

        await Helpdesk(provider).SaveFaqAsync(
            null, Faq(question: "First question?", sequence: 1));

        IReadOnlyList<FaqDto> listed = await Helpdesk(provider).FaqsAsync();

        Assert.Equal("First question?", listed[0].Question);
        Assert.Equal("Second question?", listed[1].Question);
    }

    [SkippableFact]
    public async Task FaqsCanBeFilteredToOneCategory()
    {
        ServiceProvider provider = await ArrangeAsync();

        await Helpdesk(provider).SaveFaqAsync(null, Faq(category: TicketCategory.Payroll));

        await Helpdesk(provider).SaveFaqAsync(
            null, Faq(question: "How much leave?", category: TicketCategory.Leave));

        FaqDto leave = Assert.Single(
            await Helpdesk(provider).FaqsAsync(TicketCategory.Leave));

        Assert.Equal("How much leave?", leave.Question);
    }

    // ── removing ────────────────────────────────────────────────────────────

    // Deleted outright, unlike most things here: an FAQ holds no record of anybody and
    // nothing points at it, so leaving a stale answer published is the worse outcome.
    [SkippableFact]
    public async Task AnFaqIsRemoved()
    {
        ServiceProvider provider = await ArrangeAsync();

        Guid id = (await Helpdesk(provider).SaveFaqAsync(null, Faq())).Faq!.Id;

        Assert.Equal(
            TicketOutcome.Succeeded, await Helpdesk(provider).RemoveFaqAsync(id));

        Assert.Empty(await Helpdesk(provider).FaqsAsync(includeDrafts: true));
    }

    [SkippableFact]
    public async Task RemovingAnFaqThatDoesNotExistIsNotFound()
    {
        ServiceProvider provider = await ArrangeAsync();

        Assert.Equal(
            TicketOutcome.NotFound, await Helpdesk(provider).RemoveFaqAsync(Guid.NewGuid()));
    }
}
