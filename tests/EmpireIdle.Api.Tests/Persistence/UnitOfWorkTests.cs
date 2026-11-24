using EmpireIdle.Api.Tests.Infrastructure;
using EmpireIdle.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace EmpireIdle.Api.Tests.Persistence;

/// <summary>
/// Невдалий коміт: справжня причина має дійти до викликача, а не загубитись за винятком відкату.
/// Коміт ламає відкладене обмеження унікальності — Postgres перевіряє його лише на COMMIT.
/// </summary>
[Collection("postgres")]
public class UnitOfWorkTests
{
    private readonly TestApiFactory _factory;

    public UnitOfWorkTests(PostgresFixture postgres) => _factory = postgres.Factory;

    [Fact]
    public async Task CommitTransaction_ShouldSurfaceTheCommitError_AndLetTheCallerRollBackQuietly()
    {
        using var scope = _factory.Services.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var unitOfWork = new UnitOfWork(context);

        // Тимчасова таблиця живе в межах з'єднання — тримаємо його відкритим на весь тест
        await context.Database.OpenConnectionAsync();
        await context.Database.ExecuteSqlRawAsync(
            "CREATE TEMP TABLE uow_probe (id int UNIQUE DEFERRABLE INITIALLY DEFERRED)");

        await unitOfWork.BeginTransactionAsync();
        await context.Database.ExecuteSqlRawAsync("INSERT INTO uow_probe VALUES (1), (1)");

        // Шаблон викликачів (реєстрація, чат, вихід із клану): коміт у try, відкат у catch
        var error = await Assert.ThrowsAsync<PostgresException>(async () =>
        {
            try
            {
                await unitOfWork.CommitTransactionAsync();
            }
            catch
            {
                await unitOfWork.RollbackTransactionAsync(CancellationToken.None);
                throw;
            }
        });

        Assert.Equal(PostgresErrorCodes.UniqueViolation, error.SqlState);

        // Транзакцію закрито — наступна починається без «Transaction is already started»
        await unitOfWork.BeginTransactionAsync();
        await unitOfWork.RollbackTransactionAsync();
    }
}
