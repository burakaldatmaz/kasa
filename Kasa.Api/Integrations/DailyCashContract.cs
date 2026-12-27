#nullable enable
namespace DailyCash.V1;

// Wire contract. Keep both deployments independently buildable.
internal sealed record CashEvent(int TenantId, int BranchId, PaymentEvent? Payment, FleetEvent? Fleet, ExpenseEvent? Expense = null);
internal sealed record ExpenseEvent(int TransactionId, Guid OperationId, DateTime OccurredUtc,
    string CategoryCode, string Method, string Currency, long Satang, string? Description);
internal sealed record PaymentEvent(int PaymentId, int? CashTransactionId, string Kind, Guid OperationId,
    int ReservationId, string ReservationCode, string? Plate, DateTime OccurredUtc, string Method,
    string Currency, long Satang, string Description, PaymentPart[] Parts,
    int? OriginalId = null, int? VoidId = null);
internal sealed record PaymentPart(string Category, long Satang);
internal sealed record FleetEvent(DateOnly Day, long Revision, int Total, int Broken, int Rented, int Started, int Ended);
