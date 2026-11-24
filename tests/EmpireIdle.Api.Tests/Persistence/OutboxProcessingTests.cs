using EmpireIdle.Api.Tests.Infrastructure;
using EmpireIdle.Infrastructure.Persistence;
using EmpireIdle.Infrastructure.Persistence.Outbox;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace EmpireIdle.Api.Tests.Persistence;

/// <summary>
/// Невдача обробника пишеться під замком рядка й тримає паузу: повідомлення, що щойно впало,
/// не береться знову ні цим, ні іншим інстансом, поки пауза не мине.
/// </summary>
[Collection("postgres")]
public class OutboxProcessingTests
{
    private readonly TestApiFactory _factory;

    public OutboxProcessingTests(PostgresFixture postgres) => _factory = postgres.Factory;

    private OutboxProcessor Processor()
        => new(_factory.Services.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new OutboxSettings()), TimeProvider.System, NullLogger<OutboxProcessor>.Instance);

    private async Task<Guid> SeedBrokenMessageAsync()
    {
        using var scope = _factory.Services.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var message = new OutboxMessage
        {
            Id = Guid.NewGuid(),
            // Невідомий тип — обробка гарантовано падає
            Type = "NoSuchEvent",
            Payload = "{}",
            OccurredAt = DateTime.UtcNow,
            ServerId = 1
        };

        context.OutboxMessages.Add(message);
        await context.SaveChangesAsync();

        return message.Id;
    }

    private async Task<OutboxMessage> LoadAsync(Guid id)
    {
        using var scope = _factory.Services.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        return await context.OutboxMessages.IgnoreQueryFilters().AsNoTracking().SingleAsync(m => m.Id == id);
    }

    [Fact]
    public async Task ProcessOne_ShouldRecordTheFailureAndBackOff_WhenTheHandlerFails()
    {
        var id = await SeedBrokenMessageAsync();

        Assert.False(await Processor().ProcessesOneAsync(id, CancellationToken.None));

        var failed = await LoadAsync(id);
        Assert.Null(failed.ProcessedAt);
        Assert.Equal(1, failed.Attempts);
        Assert.NotNull(failed.NextAttemptAt);
        Assert.True(failed.NextAttemptAt > DateTime.UtcNow);
        Assert.Contains("NoSuchEvent", failed.Error);
    }

    /// <summary>
    /// Другий інстанс зібрав id ще до невдачі першого: під замком він мусить побачити паузу й пропустити
    /// повідомлення, а не запустити його знову й не накрутити лічильник.
    /// </summary>
    [Fact]
    public async Task ProcessOne_ShouldSkipAMessageThatIsWaitingForItsRetry()
    {
        var id = await SeedBrokenMessageAsync();
        await Processor().ProcessesOneAsync(id, CancellationToken.None);

        Assert.False(await Processor().ProcessesOneAsync(id, CancellationToken.None));

        Assert.Equal(1, (await LoadAsync(id)).Attempts);
    }
}
