using EmpireIdle.Application.Common.Events;
using EmpireIdle.Application.Interfaces;
using EmpireIdle.Domain.Events;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using System.Text.Json;

namespace EmpireIdle.Infrastructure.Persistence.Outbox
{
    /// <summary>
    /// Читає незавершені події з Outbox і публікує через MediatR.
    /// Кожне повідомлення — свій scope і своя транзакція: помилка в Postgres
    /// перериває транзакцію цілком, тож спільний batch зіпсував би решту.
    /// </summary>
    public class OutboxProcessor : BackgroundService
    {
        // Ключ — FullName типу, і він же лежить у колонці Type. Перейменування
        // або перенесення події в інший namespace ламає необроблені рядки:
        // такий рефакторинг потребує міграції даних у OutboxMessages
        private static readonly Dictionary<string, Type> EventTypes =
            typeof(IDomainEvent).Assembly
            .GetTypes()
            .Where(t => typeof(IDomainEvent).IsAssignableFrom(t) && !t.IsAbstract && !t.IsInterface)
            .ToDictionary(t => t.FullName!);

        private readonly IServiceScopeFactory _scopeFactory;
        private readonly OutboxSettings _settings;
        private readonly TimeProvider _timeProvider;
        private readonly ILogger<OutboxProcessor> _logger;

        public OutboxProcessor(IServiceScopeFactory scopeFactory, IOptions<OutboxSettings> settings, TimeProvider timeProvider, ILogger<OutboxProcessor> logger)
        {
            _scopeFactory = scopeFactory;
            _settings = settings.Value;
            _timeProvider = timeProvider;
            _logger = logger;
        }

        protected override async Task ExecuteAsync(CancellationToken cancellationToken)
        {
            var delay = TimeSpan.FromSeconds(_settings.PollSeconds);

            while (!cancellationToken.IsCancellationRequested)
            {
                try
                {
                    var processed = await ProcessBatchAsync(cancellationToken);

                    // Черга не порожня — не спимо, розбираємо далі
                    if (processed == _settings.BatchSize)
                        continue;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Outbox batch failed.");
                }
                await Task.Delay(delay, cancellationToken);
            }
        }

        private async Task<int> ProcessBatchAsync(CancellationToken cancellationToken)
        {
            var now = _timeProvider.GetUtcNow().UtcDateTime;
            List<Guid> ids;

            using (var scope = _scopeFactory.CreateScope())
            {
                var context = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                // Сканер бачить усі світи: сервер конкретного повідомлення
                // встановлюється нижче, у ProcessOneAsync
                ids = await context.OutboxMessages
                    .IgnoreQueryFilters()
                    .AsNoTracking()
                    .Where(m => m.ProcessedAt == null && m.Attempts < _settings.MaxAttempts)
                    // Упале чекає своєї паузи: інакше спроби згоряли б щопрогону
                    .Where(m => m.NextAttemptAt == null || m.NextAttemptAt <= now)
                    .OrderBy(m => m.OccurredAt)
                    .Take(_settings.BatchSize)
                    .Select(m => m.Id)
                    .ToListAsync(cancellationToken);
            }

            var processed = 0;

            foreach (var id in ids)
            {
                if (await ProcessesOneAsync(id, cancellationToken))
                    processed++;
            }

            return processed;
        }

        internal async Task<bool> ProcessesOneAsync(Guid id, CancellationToken cancellationToken)
        {
            var now = _timeProvider.GetUtcNow().UtcDateTime;
            using var scope = _scopeFactory.CreateScope();
            var context = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var publisher = scope.ServiceProvider.GetRequiredService<IPublisher>();
            var notifications = scope.ServiceProvider.GetRequiredService<NotificationBuffer>();

            await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);

            // SKIP LOCKED: паралельні інстанси не візьмуть те саме повідомлення. Умови пачки повторюються під замком:
            // id збирались без блокування, і поки черга дійшла, інший інстанс міг уже записати невдачу й паузу
            var message = await context.OutboxMessages
                .FromSqlRaw("""
                    SELECT * FROM "OutboxMessages"
                    WHERE "Id" = {0} AND "ProcessedAt" IS NULL AND "Attempts" < {1}
                      AND ("NextAttemptAt" IS NULL OR "NextAttemptAt" <= {2})
                    FOR UPDATE SKIP LOCKED
                    """, id, _settings.MaxAttempts, now)
                .FirstOrDefaultAsync(cancellationToken);

            if (message is null)
                return false;

            // Невдача обробників відкочується лише до цієї точки: рядок повідомлення лишається заблокованим,
            // і лічильник спроб пишеться під тим самим замком. Інакше між відкатом і записом невдачі інший
            // інстанс устигав би взяти повідомлення повз паузу й MaxAttempts
            const string publishing = "publishing";
            await transaction.CreateSavepointAsync(publishing, cancellationToken);

            // Підписники читатимуть відфільтровані сутності — світ має бути той самий,
            // у якому подія сталася, а не той, у якому крутиться воркер
            scope.ServiceProvider.GetRequiredService<IServerContext>().UseServer(message.ServerId);

            try
            {
                if (!EventTypes.TryGetValue(message.Type, out var eventType))
                    throw new InvalidOperationException($"Unknown domain event type '{message.Type}'.");

                var domainEvent = (IDomainEvent)JsonSerializer.Deserialize(message.Payload, eventType)!;

                var notificationType = typeof(DomainEventNotification<>).MakeGenericType(eventType);
                var notification = (INotification)Activator.CreateInstance(notificationType, domainEvent)!;

                // Хендлери працюють у тому ж контексті, отже їхні зміни
                // комітяться разом із позначкою "оброблено". Пуші — лише після коміту
                notifications.Defer();
                await publisher.Publish(notification, cancellationToken);

                message.ProcessedAt = now;
                await context.SaveChangesAsync(cancellationToken);
                await transaction.CommitAsync(cancellationToken);

                foreach (var failure in await notifications.FlushAsync())
                    _logger.LogWarning(failure, "Realtime push for outbox message {MessageId} of type {Type} failed", id, message.Type);

                return true;
            }
            catch (Exception ex)
            {
                // Відкат — і пуші, що встигли стати в чергу, не летять
                notifications.Discard();

                // Зупинка сервера — не невдача події: спробу не рахуємо, наступний запуск візьме її знову
                if (cancellationToken.IsCancellationRequested)
                {
                    await transaction.RollbackAsync(CancellationToken.None);
                    throw;
                }

                _logger.LogError(ex, "Failed to publish outbox message {MessageId} of type {Type}", id, message.Type);

                try
                {
                    await transaction.RollbackToSavepointAsync(publishing, CancellationToken.None);
                    context.ChangeTracker.Clear();
                    await RecordFailureAsync(context, id, message.Attempts, ex.Message, now, CancellationToken.None);
                    await transaction.CommitAsync(CancellationToken.None);
                }
                catch (Exception recordError)
                {
                    // Упав сам коміт — транзакції вже немає, точки збереження теж. Пишемо невдачу окремо, як раніше:
                    // вікно гонки тут лишається, але це рідкісний шлях
                    _logger.LogWarning(recordError, "Outbox message {MessageId}: recording the failure under the lock failed", id);
                    await transaction.RollbackAsync(CancellationToken.None);

                    using var retryScope = _scopeFactory.CreateScope();
                    await RecordFailureAsync(retryScope.ServiceProvider.GetRequiredService<AppDbContext>(), id, message.Attempts,
                        ex.Message, now, CancellationToken.None);
                }

                return false;
            }
        }

        /// <summary>Пауза перед наступною спробою: подвоюється з кожною невдачею до стелі.</summary>
        public static TimeSpan RetryDelay(int failedAttempts, OutboxSettings settings)
        {
            var seconds = settings.RetryBaseSeconds * Math.Pow(2, Math.Max(0, failedAttempts - 1));

            return TimeSpan.FromSeconds(Math.Min(seconds, settings.RetryMaxSeconds));
        }

        /// <summary>
        /// Пише лічильник спроб і паузу. Зазвичай — у транзакції, що тримає замок рядка; оброблене повідомлення
        /// не чіпає: невдача, записана поверх успіху іншого інстансу, повернула б його в чергу.
        /// </summary>
        private async Task RecordFailureAsync(AppDbContext context, Guid id, int attemptsBefore, string error, DateTime now,
            CancellationToken cancellationToken)
        {
            var retryAt = now + RetryDelay(attemptsBefore + 1, _settings);

            await context.OutboxMessages
                .IgnoreQueryFilters()
                .Where(m => m.Id == id && m.ProcessedAt == null)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(m => m.Attempts, m => m.Attempts + 1)
                    .SetProperty(m => m.NextAttemptAt, retryAt)
                    .SetProperty(m => m.Error, error.Length > 2000 ? error[..2000] : error),
                    cancellationToken);
        }
    }
}
