namespace TrackWashingMachine.Models;

public class Payment
{
    public int Id { get; set; }
    public int UserId { get; set; }
    public string Month { get; set; } = "";    // "2026-03"
    public double AmountPaid { get; set; }
    public DateTime? PaidAt { get; set; }
    public string Notes { get; set; } = "";
}

/// <summary>Combined billing view for a user in a given month.</summary>
public class MonthlyBill
{
    public int UserId { get; set; }
    public string Username { get; set; } = "";
    public string Apartment { get; set; } = "";
    public string Month { get; set; } = "";

    public double TotalHours { get; set; }
    public int CycleCount { get; set; }
    /// <summary>Total kWh from device energy API — accurate per-cycle measurement.</summary>
    public double TotalKWh { get; set; }

    /// €0.50 per 60-min block, ceiling per cycle, cycles ≤5 min are free.
    /// Computed in SQL as SUM(CEIL(MAX(0,(minutes-5)/60)) × 0.50).
    public double AmountDue { get; set; }
    public double AmountPaid { get; set; }
    public double Balance => Math.Round(AmountDue - AmountPaid, 2);

    public bool FullyPaid => Balance <= 0.001;
    public int? PaymentId { get; set; }
    public string Notes { get; set; } = "";
    public DateTime? PaidAt { get; set; }
    /// <summary>Sum of overpayments from all other months — credit available to offset this month's due.</summary>
    public double AvailableCredit { get; set; }
    /// <summary>Net amount still owed after applying available credit.</summary>
    public double NetDue => Math.Max(0, Math.Round(Balance - AvailableCredit, 2));
}

/// <summary>
/// A user's cumulative lifetime position: everything ever charged vs everything ever paid.
/// This is the authoritative "does this tenant owe money" figure — overpayments in one
/// month offset debts in another, and months that only have a payment (no cycles) count too.
/// </summary>
public class UserBalance
{
    public int UserId { get; set; }
    public string Username { get; set; } = "";
    public string Apartment { get; set; } = "";
    public bool IsArchived { get; set; }
    public double TotalDue { get; set; }
    public double TotalPaid { get; set; }
    /// <summary>Positive = tenant owes us. Negative = tenant is in credit.</summary>
    public double Net => Math.Round(TotalDue - TotalPaid, 2);
    public double Owed  => Math.Max(0,  Net);
    public double Credit => Math.Max(0, -Net);
    /// <summary>Per-month ledger, oldest first. Includes settled, unpaid, and credit months.</summary>
    public List<UserMonthHistory> Months { get; set; } = new();
}

/// <summary>
/// One line on a bank-statement-style ledger: either a cycle charge or a payment.
/// Charges are per cycle, and because the billing ceiling is applied per cycle and then
/// summed, the charges in a month add up exactly to that month's AmountDue.
/// </summary>
public class LedgerEntry
{
    public DateTime Date { get; set; }
    /// <summary>"charge" or "payment".</summary>
    public string Kind { get; set; } = "";
    public double Charge  { get; set; }
    public double Payment { get; set; }
    /// <summary>Running balance after this line. Positive = tenant owes.</summary>
    public double Balance { get; set; }

    // Charge detail
    public int?    RecordId { get; set; }
    public string? Machine  { get; set; }
    public double? Minutes  { get; set; }
    public double? Kwh      { get; set; }

    // Payment detail
    public string? Month { get; set; }
    public string? Notes { get; set; }
}

/// <summary>Unpaid balance from a prior month for a user.</summary>
public class OverdueBill
{
    public int UserId { get; set; }
    public string Username { get; set; } = "";
    public string Apartment { get; set; } = "";
    public string Month { get; set; } = "";
    public double Balance { get; set; }
}

/// <summary>One month's usage + payment for a single user (used in history view).</summary>
public class UserMonthHistory
{
    public string Month { get; set; } = "";
    public int CycleCount { get; set; }
    public double TotalHours { get; set; }
    public double TotalKWh { get; set; }
    /// €0.50 per 60-min block, ceiling per cycle, cycles ≤5 min are free.
    /// Computed in SQL as SUM(CEIL(MAX(0,(minutes-5)/60)) × 0.50).
    public double AmountDue { get; set; }
    public double AmountPaid { get; set; }
    public double Balance => Math.Round(AmountDue - AmountPaid, 2);
    public bool FullyPaid => Balance <= 0.001;
    public string Notes { get; set; } = "";
    public DateTime? PaidAt { get; set; }
}
