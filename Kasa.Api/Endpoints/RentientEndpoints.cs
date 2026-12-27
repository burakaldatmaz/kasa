using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DailyCash.V1;
using Kasa.Api.Contracts;
using Kasa.Api.Data;
using Kasa.Domain;
using Microsoft.EntityFrameworkCore;

namespace Kasa.Api.Endpoints;

internal static class RentientEndpoints
{
    private static readonly DateTimeOffset FirstFinancialInstant = new(2026, 12, 26, 17, 0, 0, TimeSpan.Zero);
    private static readonly DateOnly FirstFleetDay = new(2026, 12, 28);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly TimeZoneInfo Bangkok = TimeZoneInfo.FindSystemTimeZoneById("Asia/Bangkok");
    private static readonly Dictionary<string, string> Names = new()
    {
        ["rental"] = "Kiralama", ["extension"] = "Kiralama Uzatma", ["fuel"] = "Eksik Yakıt Tahsilatı",
        ["service"] = "Ekstra Servis", ["damage"] = "Hasar", ["other"] = "Diğer", ["refund"] = "İade"
    };

    internal static void MapRentientEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/integrations/rentient/status", async (IConfiguration config, KasaDbContext db, CancellationToken ct) =>
        {
            var settings = config.GetSection("Rentient");
            var enabled = settings.GetValue<bool>("Enabled") && settings["Secret"] is { Length: >= 32 }
                && settings.GetValue<int>("TenantId") > 0 && settings.GetValue<int>("BranchId") > 0;
            var last = await db.RentientReceipts.MaxAsync(r => (DateTime?)r.ReceivedUtc, ct);
            return Results.Ok(new
            {
                enabled,
                payments = enabled && settings.GetValue<bool>("PaymentsEnabled") &&
                    settings.GetValue<DateTimeOffset?>("FinancialStartUtc") >= FirstFinancialInstant,
                fleet = enabled && settings.GetValue<bool>("FleetEnabled") &&
                    settings.GetValue<DateOnly?>("FleetStartDate") >= FirstFleetDay,
                expenses = enabled && settings.GetValue<bool>("ExpensesEnabled") &&
                    settings.GetValue<DateTimeOffset?>("ExpenseStartUtc") >= FirstFinancialInstant,
                lastReceivedUtc = last.HasValue ? DateTime.SpecifyKind(last.Value, DateTimeKind.Utc) : (DateTime?)null,
                lines = await db.RentientLines.CountAsync(ct),
                fleetDays = await db.RentientFleets.CountAsync(ct)
            });
        }).RequireAuthorization();
        // This endpoint authenticates the signed bytes, never the browser's cookie.
        app.MapPost("/api/integrations/rentient/v1/events", Receive).AllowAnonymous();
    }

    private static async Task<IResult> Receive(HttpRequest request, IConfiguration config, TimeProvider clock,
        KasaDbContext db, CancellationToken ct)
    {
        var settings = config.GetSection("Rentient");
        var secret = settings["Secret"];
        if (!settings.GetValue<bool>("Enabled") || secret is not { Length: >= 32 }) return Results.NotFound();
        if (request.ContentLength is not (> 0 and <= 32768)) return Results.StatusCode(413);
        var now = clock.GetUtcNow();
        var timestamp = request.Headers["X-Rentient-Time"].ToString();
        var signature = request.Headers["X-Rentient-Signature"].ToString();
        if (!long.TryParse(timestamp, out var seconds) || seconds < now.ToUnixTimeSeconds() - 300 ||
            seconds > now.ToUnixTimeSeconds() + 300 || signature.Length != 64) return Results.Unauthorized();
        var bytes = new byte[(int)request.ContentLength.Value];
        await request.Body.ReadExactlyAsync(bytes, ct);
        using var mac = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, Encoding.UTF8.GetBytes(secret));
        mac.AppendData(Encoding.UTF8.GetBytes("rentient.dailycash.v1." + timestamp + "."));
        mac.AppendData(bytes);
        if (!CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(signature),
            Encoding.ASCII.GetBytes(Convert.ToHexString(mac.GetHashAndReset())))) return Results.Unauthorized();

        CashEvent? evt;
        try { evt = JsonSerializer.Deserialize<CashEvent>(bytes, Json); }
        catch (JsonException) { return Results.BadRequest(); }
        if (evt == null || (evt.Payment == null ? 0 : 1) + (evt.Fleet == null ? 0 : 1) +
            (evt.Expense == null ? 0 : 1) != 1) return Results.BadRequest();
        if (evt.TenantId <= 0 || evt.BranchId <= 0 || evt.TenantId != settings.GetValue<int>("TenantId")
            || evt.BranchId != settings.GetValue<int>("BranchId")) return Results.StatusCode(403);

        var key = $"{evt.TenantId}/{evt.BranchId}/";
        if (evt.Payment is { } p)
        {
            var start = settings.GetValue<DateTimeOffset?>("FinancialStartUtc");
            if (!settings.GetValue<bool>("PaymentsEnabled") || !start.HasValue ||
                start.Value < FirstFinancialInstant ||
                p.OccurredUtc.Kind != DateTimeKind.Utc || p.OccurredUtc < start.Value.UtcDateTime ||
                p.OccurredUtc > now.UtcDateTime.AddMinutes(5)) return Results.StatusCode(403);
            key += $"payment/{p.PaymentId}";
        }
        else if (evt.Expense is { } expense)
        {
            var start = settings.GetValue<DateTimeOffset?>("ExpenseStartUtc");
            if (!settings.GetValue<bool>("ExpensesEnabled") || !start.HasValue ||
                start.Value < FirstFinancialInstant ||
                expense.OccurredUtc.Kind != DateTimeKind.Utc || expense.OccurredUtc < start.Value.UtcDateTime ||
                expense.OccurredUtc > now.UtcDateTime.AddMinutes(5)) return Results.StatusCode(403);
            key += $"expense/{expense.TransactionId}";
        }
        else
        {
            var f = evt.Fleet!;
            var start = settings.GetValue<DateOnly?>("FleetStartDate");
            if (!settings.GetValue<bool>("FleetEnabled") || !start.HasValue || start < FirstFleetDay
                || f.Day < start || f.Day > LocalDay(now.UtcDateTime)) return Results.StatusCode(403);
            key += $"fleet/{f.Day:yyyy-MM-dd}/{f.Revision}";
        }

        // SQLite's immediate transaction serializes the ownership check and the write.
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var digest = Convert.ToHexString(SHA256.HashData(bytes));
        var prior = await db.RentientReceipts.FindAsync([key], ct);
        if (prior != null)
            return prior.Digest == digest ? Results.Ok(digest) : Results.Conflict("source_changed");
        var error = evt switch
        {
            { Payment: { } payment } => await ImportPayment(db, evt, key, payment, now.UtcDateTime, ct),
            { Expense: { } cost } => await ImportExpense(db, evt, key, cost, now.UtcDateTime, ct),
            _ => await ImportFleet(db, evt, evt.Fleet!, ct)
        };
        if (error != null) return error;
        db.RentientReceipts.Add(new RentientReceipt
            { Key = key, Payload = Encoding.UTF8.GetString(bytes), Digest = digest, ReceivedUtc = now.UtcDateTime });
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return Results.Ok(digest);
    }

    private static DateOnly LocalDay(DateTime utc) => DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(utc, Bangkok));

    private static async Task<IResult?> ImportFleet(KasaDbContext db, CashEvent e, FleetEvent f, CancellationToken ct)
    {
        if (f.Revision < 1 || (long)f.Broken + f.Rented > f.Total) return Results.BadRequest();
        var error = FleetEndpoints.Validate(new(f.Total, f.Broken, f.Rented, f.Started, f.Ended));
        if (error != null) return error;
        var row = await db.FleetSnapshots.SingleOrDefaultAsync(x => x.Date == f.Day, ct);
        if (row == null)
        {
            row = new FleetSnapshot { Date = f.Day };
            db.FleetSnapshots.Add(row);
        }
        else
        {
            var owner = await db.RentientFleets.FindAsync([row.Id], ct);
            if (owner == null || owner.TenantId != e.TenantId || owner.BranchId != e.BranchId)
                return Results.Conflict("manual_fleet");
            if (f.Revision <= owner.Revision) return Results.Conflict("stale_revision");
            owner.Revision = f.Revision;
        }
        row.TotalBikes = f.Total;
        row.BrokenBikes = f.Broken;
        row.RentedBikes = f.Rented;
        row.StartedReservations = f.Started;
        row.EndedReservations = f.Ended;
        if (row.Id == 0)
        {
            await db.SaveChangesAsync(ct);
            db.RentientFleets.Add(new RentientFleet { TenantId = e.TenantId, BranchId = e.BranchId,
                FleetSnapshotId = row.Id, Revision = f.Revision });
        }
        return null;
    }

    private static async Task<IResult?> ImportExpense(KasaDbContext db, CashEvent e, string key, ExpenseEvent cost,
        DateTime now, CancellationToken ct)
    {
        if (cost.TransactionId <= 0 || cost.OperationId == Guid.Empty || cost.Satang <= 0 || cost.Currency != "THB"
            || cost.Method is not ("Cash" or "BankTransfer")) return Results.BadRequest();
        var name = cost.CategoryCode switch
        {
            "MAINTENANCE" or "REPAIR" or "TIRES" or "INSTALLED_PARTS" => "Servis Bakım",
            "FUEL_PURCHASE" => "Yakıt Alım",
            "DRINKING_WATER" => "Su Alım",
            "DELIVERY_EXPENSE" or "VEHICLE_TRANSPORT" => "Nakliye",
            "OFFICE_RENT" => "Kira",
            "ELECTRICITY" => "Elektrik",
            "SALARY" => "Maaş",
            _ => null
        };
        if (name == null) return Results.Conflict("expense_mapping_required");
        var date = LocalDay(cost.OccurredUtc);
        if (await db.Transactions.AnyAsync(t => t.Date == date && t.Type == TransactionType.Expense
            && t.AmountSatang == cost.Satang && !db.RentientLines.Any(r => r.TransactionId == t.Id), ct))
            return Results.Conflict("possible_manual_duplicate");
        var categories = await db.Categories.Where(c => c.Name == name && c.IsActive &&
            c.Type == TransactionType.Expense).ToListAsync(ct);
        if (categories.Count != 1) return Results.Conflict("category_not_configured");
        var note = $"Rentient #{cost.TransactionId} | {cost.Description ?? name}";
        var transaction = new Transaction { Date = date, CreatedAt = now, AmountSatang = cost.Satang,
            Type = TransactionType.Expense, CategoryId = categories[0].Id, PaymentMethod = Enum.Parse<PaymentMethod>(cost.Method),
            Note = note.Length <= 500 ? note : note[..499] + "…" };
        db.RentientLines.Add(new RentientLine { TenantId = e.TenantId, BranchId = e.BranchId, SourceKey = key,
            Transaction = transaction, OccurredUtc = cost.OccurredUtc, LineNumber = 1 });
        return null;
    }

    private static async Task<IResult?> ImportPayment(KasaDbContext db, CashEvent e, string key, PaymentEvent p,
        DateTime now, CancellationToken ct)
    {
        if (p.PaymentId <= 0 || p.ReservationId <= 0 || p.OperationId == Guid.Empty || p.Currency != "THB"
            || p.Satang <= 0 || p.Method is not ("Cash" or "CreditCard" or "BankTransfer")
            || p.Kind is not ("Payment" or "DepositOffset" or "Refund" or "Void" or "RefundVoid" or "Replacement")
            || p.Parts is not { Length: > 0 and <= 20 } || p.Parts.Any(x => x == null || x.Satang <= 0
                || string.IsNullOrEmpty(x.Category) || !Names.ContainsKey(x.Category))
            || p.Parts.Sum(x => (decimal)x.Satang) != p.Satang) return Results.BadRequest();
        var method = Enum.Parse<PaymentMethod>(p.Method);
        var refund = p.Kind is "Void" or "Refund";
        if (p.Parts.Any(x => (x.Category == "refund") != refund)) return Results.BadRequest();
        var type = refund ? TransactionType.Expense : TransactionType.Income;
        var date = LocalDay(p.OccurredUtc);
        var note = string.Join(" | ", new[] { p.ReservationCode, p.Plate, p.Description }
            .Where(x => !string.IsNullOrWhiteSpace(x)));
        if (note.Length > 500) note = note[..499] + "…";

        if (p.Kind == "Replacement")
        {
            if (p.OriginalId is not > 0 || p.VoidId is not > 0 || p.PaymentId == p.OriginalId)
                return Results.BadRequest();
            var originalKey = $"{e.TenantId}/{e.BranchId}/payment/{p.OriginalId}";
            var receipt = await db.RentientReceipts.FindAsync([originalKey], ct);
            if (receipt == null) return Results.StatusCode(425);
            var original = JsonSerializer.Deserialize<CashEvent>(receipt.Payload, Json)?.Payment;
            if (original == null || original.ReservationId != p.ReservationId ||
                original.Kind is not ("Payment" or "Replacement") || original.Satang != p.Satang ||
                p.PaymentId == p.VoidId || p.VoidId == p.OriginalId)
                return Results.Conflict("replacement_mismatch");
            var prior = await db.RentientLines.Include(x => x.Transaction).Where(x =>
                x.TenantId == e.TenantId && x.BranchId == e.BranchId && x.SourceKey == originalKey).ToListAsync(ct);
            if (prior.Count == 0) return Results.Conflict("already_replaced");
            if (prior.Any(x => x.Transaction.Type != TransactionType.Income)
                || prior.Sum(x => x.Transaction.AmountSatang) != p.Satang) return Results.Conflict("replacement_mismatch");
            foreach (var link in prior)
            {
                link.SourceKey = key;
                link.Transaction.PaymentMethod = method;
                link.Transaction.Note = note;
            }
            return null;
        }

        // A similar manual entry is a review item, never proof that two events are identical.
        var amounts = p.Parts.Select(x => x.Satang).Append(p.Satang).ToArray();
        if (await db.Transactions.AnyAsync(t => t.Date == date && t.Type == type && amounts.Contains(t.AmountSatang)
                && !db.RentientLines.Any(r => r.TransactionId == t.Id), ct))
            return Results.Conflict("possible_manual_duplicate");

        var categories = await db.Categories.Where(c => c.Type == type && c.IsActive).ToListAsync(ct);
        var line = 0;
        foreach (var part in p.Parts)
        {
            var matches = categories.Where(c => c.Name == Names[part.Category]).ToList();
            if (matches.Count != 1) return Results.Conflict("category_not_configured");
            var transaction = new Transaction { Date = date, CreatedAt = now, AmountSatang = part.Satang,
                Type = type, CategoryId = matches[0].Id, PaymentMethod = method, Note = note };
            db.RentientLines.Add(new RentientLine { TenantId = e.TenantId, BranchId = e.BranchId,
                SourceKey = key, Transaction = transaction, OccurredUtc = p.OccurredUtc, LineNumber = ++line });
        }
        return null;
    }
}
