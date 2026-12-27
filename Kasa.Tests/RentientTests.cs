using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Kasa.Api.Data;
using Kasa.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Configuration;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Kasa.Tests;

public sealed class RentientTests : IDisposable
{
    private const string Secret = "test-only-this-is-a-fake-test-key-012345";
    private const string Url = "/api/integrations/rentient/v1/events";
    private readonly KasaApiFactory host = new()
    {
        Overrides = {
            ["Rentient:Enabled"] = "true", ["Rentient:TenantId"] = "42", ["Rentient:BranchId"] = "7",
            ["Rentient:PaymentsEnabled"] = "true", ["Rentient:FleetEnabled"] = "true",
            ["Rentient:Secret"] = Secret, ["Rentient:FinancialStartUtc"] = "2026-12-26T17:00:00Z",
            ["Rentient:FleetStartDate"] = "2026-12-28" }
    };
    private readonly HttpClient client;
    private readonly IServiceScope scope;
    private readonly KasaDbContext db;
    private static readonly DateOnly Day = new(2026,12,28);

    public RentientTests()
    {
        host.Clock.Advance(TimeSpan.FromDays(197));
        client = host.CreateClient();
        scope = host.Services.CreateScope();
        db = scope.ServiceProvider.GetRequiredService<KasaDbContext>();
    }
    public void Dispose() { scope.Dispose(); client.Dispose(); host.Dispose(); }

    private async Task<HttpStatusCode> Send(object? payment = null, object? fleet = null, int tenantId = 42,
        int branchId = 7, int skew = 0, string secret = Secret, object? expense = null)
    {
        var body = JsonSerializer.Serialize(new { tenantId, branchId, payment, fleet, expense });
        var timestamp = host.Clock.GetUtcNow().AddSeconds(skew).ToUnixTimeSeconds().ToString();
        var sign = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret),
            Encoding.UTF8.GetBytes($"rentient.dailycash.v1.{timestamp}.{body}"));
        using var req = new HttpRequestMessage(HttpMethod.Post, Url) { Content = new StringContent(body, Encoding.UTF8,"application/json") };
        req.Headers.Add("X-Rentient-Time", timestamp);
        req.Headers.Add("X-Rentient-Signature", Convert.ToHexString(sign));
        using var sender = host.Server.CreateClient();
        using var result = await sender.SendAsync(req);
        if (result.IsSuccessStatusCode)
            Assert.Equal(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(body))), await result.Content.ReadFromJsonAsync<string>());
        return result.StatusCode;
    }

    private static object Payment(int paymentId = 11, string kind = "Payment", string method = "CreditCard",
        string occurredUtc = "2026-12-27T17:00:00Z", long satang = 10025) =>
        new { paymentId, kind, reservationId = 8, reservationCode = "RES-8", plate = "BKK",
            operationId = "37451136-e71c-455c-ac56-8a53e857bb95", occurredUtc, method,
            currency = "THB", satang, description = kind, originalId = 11, voidId = 13,
            parts = kind is "Refund" or "Void" ? new[] { new { category = "refund", satang } } :
                [new {category = "rental", satang = 10000L}, new {category = "fuel", satang = 25L}] };
    private static object Fleet(int revision, int rented = 4) => new
        { day = Day, revision, total = 10, broken = 2, rented, started = 2, ended = 1 };

    [Fact]
    public async Task Integration_default_is_disabled_and_status_is_private()
    {
        using var anonymous = host.Server.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/integrations/rentient/status")).StatusCode);
        var settings = scope.ServiceProvider.GetRequiredService<IConfiguration>();
        settings["Rentient:Enabled"] = null;
        Assert.Equal(HttpStatusCode.NotFound, await Send(Payment()));
        Assert.Empty(db.Transactions);
    }

    [Fact]
    public async Task Scope_time_signature_and_unapproved_kinds_fail_closed()
    {
        Assert.Equal(HttpStatusCode.Unauthorized, await Send(Payment(), secret:"bad"));
        Assert.Equal(HttpStatusCode.Unauthorized, await Send(Payment(), skew:-301));
        Assert.Equal(HttpStatusCode.Forbidden, await Send(Payment(), tenantId:43));
        Assert.Equal(HttpStatusCode.Forbidden, await Send(Payment(), branchId:2));
        Assert.Equal(HttpStatusCode.Forbidden, await Send(Payment(occurredUtc:"2026-12-26T16:59:59Z")));
        Assert.Equal(HttpStatusCode.BadRequest, await Send(Payment(kind:"Expense")));
        Assert.Equal(HttpStatusCode.BadRequest, await Send(Payment(satang:10021)));
        Assert.Empty(db.RentientReceipts);
        Assert.Empty(db.Transactions);
    }

    [Fact]
    public async Task Split_replay_method_correction_and_refund_are_atomic()
    {
        Assert.Equal(HttpStatusCode.OK, await Send(Payment()));
        Assert.Equal(HttpStatusCode.OK, await Send(Payment()));
        Assert.Equal(HttpStatusCode.Conflict, await Send(Payment(method:"Cash")));
        Assert.Equal(2, db.Transactions.Count());
        var list = await client.GetFromJsonAsync<JsonElement>("/api/transactions?date=2026-12-28");
        Assert.Equal("2026-12-27T17:00:00Z", list[0].GetProperty("rentientOccurredUtc").GetString());
        var status = await client.GetFromJsonAsync<JsonElement>("/api/integrations/rentient/status");
        Assert.False(status.GetProperty("expenses").GetBoolean());
        Assert.Equal(2, status.GetProperty("lines").GetInt32());
        Assert.All(db.Transactions, t => Assert.Equal(Day, t.Date));
        var report = await client.GetFromJsonAsync<JsonElement>("/api/reports/daily?date=2026-12-28");
        Assert.Equal(351, report.GetProperty("posFee").GetInt64());
        Assert.Equal(9674, report.GetProperty("dayNet").GetInt64());
        Assert.Equal(HttpStatusCode.OK, await Send(Payment(12,"Replacement","Cash")));
        report = await client.GetFromJsonAsync<JsonElement>("/api/reports/daily?date=2026-12-28");
        Assert.Equal(0, report.GetProperty("posFee").GetInt64());
        Assert.Equal(10025, report.GetProperty("dayNet").GetInt64());
        Assert.All(db.Transactions.AsNoTracking(), t => Assert.Equal(PaymentMethod.Cash, t.PaymentMethod));
        Assert.Equal(HttpStatusCode.Conflict, await Send(Payment(15,"Refund","Cash")));
        db.Categories.Add(new Category { Name = "İade", Type = TransactionType.Expense, IsActive = true });
        await db.SaveChangesAsync();
        Assert.Equal(HttpStatusCode.OK, await Send(Payment(15,"Refund","Cash")));
        Assert.Equal(3, db.Transactions.Count());
        Assert.Equal(10025L, db.Transactions.Single(x => x.Type == TransactionType.Expense).AmountSatang);
        Assert.Equal(HttpStatusCode.Conflict, (await client.DeleteAsync("/api/transactions/1")).StatusCode);
    }

    [Fact]
    public async Task Manual_fleet_and_expenses_stay_untouched()
    {
        db.FleetSnapshots.Add(new() { Date = Day, TotalBikes = 20, RentedBikes = 9 });
        db.Transactions.Add(new() { Date = Day, CategoryId = 7, Type = TransactionType.Expense, AmountSatang = 10025, Note = "manuel" });
        await db.SaveChangesAsync();
        Assert.Equal(HttpStatusCode.Conflict, await Send(fleet: Fleet(1)));
        Assert.Equal(HttpStatusCode.OK, await Send(Payment(kind:"DepositOffset",method:"Cash")));
        Assert.Equal(HttpStatusCode.OK, await Send(Payment(kind:"DepositOffset",method:"Cash")));
        Assert.Equal(9, db.FleetSnapshots.AsNoTracking().Single().RentedBikes);
        Assert.Equal("manuel", db.Transactions.AsNoTracking().Single(x => x.Type == TransactionType.Expense).Note);
        Assert.Equal(10025L, db.Transactions.Where(x => x.Type == TransactionType.Income).Sum(x => x.AmountSatang));
    }

    [Fact]
    public async Task Expenses_are_off_unless_separately_enabled_and_dated()
    {
        var cost = new { transactionId = 11, operationId = Guid.NewGuid(), categoryCode = "FUEL_PURCHASE",
            occurredUtc = "2026-12-27T17:00:00Z", method = "BankTransfer", currency = "THB", satang = 1525L };
        Assert.Equal(HttpStatusCode.Forbidden, await Send(expense: cost));
        var settings = scope.ServiceProvider.GetRequiredService<IConfiguration>();
        settings["Rentient:ExpensesEnabled"] = "true";
        Assert.Equal(HttpStatusCode.Forbidden, await Send(expense: cost));
        settings["Rentient:ExpenseStartUtc"] = "2026-12-27T17:00:00Z";
        Assert.Equal(HttpStatusCode.Conflict, await Send(expense: cost with { categoryCode = "STAFF_ADVANCE" }));
        Assert.Equal(HttpStatusCode.OK, await Send(expense: cost));
        Assert.Equal(HttpStatusCode.OK, await Send(expense: cost));
        Assert.Equal(HttpStatusCode.OK, await Send(Payment()));
        Assert.Equal(1525L, db.Transactions.Single(t => t.Type == TransactionType.Expense).AmountSatang);
        Assert.Equal(2, db.RentientReceipts.Count());
    }

    [Fact]
    public async Task Similar_manual_income_is_quarantined_without_writes()
    {
        db.Transactions.Add(new() { Date = Day, CategoryId = 1, Type = TransactionType.Income,
            AmountSatang = 10025, Note = "mevcut gelir" });
        await db.SaveChangesAsync();
        Assert.Equal(HttpStatusCode.Conflict, await Send(Payment()));
        Assert.Equal("mevcut gelir", Assert.Single(db.Transactions.AsNoTracking()).Note);
        Assert.Empty(db.RentientReceipts);
        Assert.Empty(db.RentientLines);
    }

    [Fact]
    public async Task Upgrade_preserves_manual_transactions_and_fleet()
    {
        await using var isolated = new KasaDbContext(new DbContextOptionsBuilder<KasaDbContext>()
            .UseSqlite("Data Source=:memory:").Options);
        await isolated.Database.OpenConnectionAsync();
        var migrator = isolated.Database.GetService<IMigrator>();
        await migrator.MigrateAsync("20260704033306_AddDepositReceiptExtraFields");
        isolated.FleetSnapshots.Add(new() { Date = Day, TotalBikes = 21, RentedBikes = 10 });
        isolated.Transactions.Add(new() { Date = Day, CategoryId = 7, Type = TransactionType.Expense,
            AmountSatang = 3125, Note = "manuel" });
        await isolated.SaveChangesAsync();
        isolated.ChangeTracker.Clear();
        await migrator.MigrateAsync();
        Assert.Equal(3125L, Assert.Single(isolated.Transactions).AmountSatang);
        Assert.Equal(21, Assert.Single(isolated.FleetSnapshots).TotalBikes);
        Assert.Empty(isolated.RentientLines);
        Assert.Empty(isolated.RentientFleets);
    }

    [Fact]
    public async Task Later_fleet_replaces_provisional_only_once()
    {
        Assert.Equal(HttpStatusCode.OK, await Send(fleet: Fleet(1)));
        Assert.Equal(HttpStatusCode.OK, await Send(fleet: Fleet(3, 6)));
        Assert.Equal(HttpStatusCode.Conflict, await Send(fleet: Fleet(2)));
        Assert.Equal(HttpStatusCode.OK, await Send(fleet: Fleet(1)));
        Assert.Equal(HttpStatusCode.BadRequest, await Send(fleet: Fleet(4, 9)));
        Assert.Equal(6, db.FleetSnapshots.Single().RentedBikes);
        var day = await client.GetFromJsonAsync<JsonElement>("/api/fleet/2026-12-28");
        Assert.True(day.GetProperty("fromRentient").GetBoolean());
        var edit = await client.PutAsJsonAsync("/api/fleet/2026-12-28", new { totalBikes = 10, brokenBikes = 1, rentedBikes = 1 });
        Assert.Equal(HttpStatusCode.Conflict, edit.StatusCode);
    }
}
