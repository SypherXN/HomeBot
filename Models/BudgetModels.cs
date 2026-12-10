using System.Text.Json.Serialization;

/// <summary>DTOs for household budgeting (separate from Money IOU tracking).</summary>
public sealed class BudgetCategoryModel
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public string? Color { get; set; }
    public string? Icon { get; set; }
    public string Visibility { get; set; } = "household";
    public bool IsTaxDeductible { get; set; }
    public int SortOrder { get; set; }
}

public sealed class BudgetAccountModel
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public string AccountType { get; set; } = "checking";
    public string Currency { get; set; } = "USD";
    public double? CreditLimit { get; set; }
    public double CurrentBalance { get; set; }
    public bool IsActive { get; set; } = true;
    public string? Color { get; set; }
    public int? OpeningBalanceTransactionId { get; set; }
    public double? OpeningBalanceAmount { get; set; }
    public string? OpeningBalanceDate { get; set; }
    public int SortOrder { get; set; }
}

public sealed class BudgetTransactionSplitModel
{
    public int Id { get; set; }
    public int? CategoryId { get; set; }
    [JsonConverter(typeof(SnowflakeUlongNullableJsonConverter))]
    public ulong? SpentByUserId { get; set; }
    public double Amount { get; set; }
}

public sealed class BudgetMerchantModel
{
    public string Merchant { get; set; } = "";
    public int? CategoryId { get; set; }
    public string? CategoryName { get; set; }
}

public sealed class BudgetTransactionListItemModel
{
    public int Id { get; set; }
    public string Type { get; set; } = "";
    public double Amount { get; set; }
    public string? AmountInput { get; set; }
    public int? CategoryId { get; set; }
    public string? CategoryName { get; set; }
    [JsonConverter(typeof(SnowflakeUlongJsonConverter))]
    public ulong SpentByUserId { get; set; }
    public string SpentByMemberLabel { get; set; } = "";
    public int? AccountId { get; set; }
    public int? TransferToAccountId { get; set; }
    /// <summary>Money credited to the destination account. Null or unset means the same as <see cref="Amount"/>.</summary>
    public double? TransferToAmount { get; set; }
    public string? Note { get; set; }
    public string? ReceiptUrl { get; set; }
    public string? Merchant { get; set; }
    public string TransactionDate { get; set; } = "";
    public string? ClearedAt { get; set; }
    public bool IsPending { get; set; }
    public string Currency { get; set; } = "USD";
    public double ExchangeRateToHome { get; set; } = 1;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? AccountIdAtDelete { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AccountCurrencyAtDelete { get; set; }
    public List<string> Tags { get; set; } = new();
    public List<BudgetTransactionSplitModel> Splits { get; set; } = new();
    public BudgetTransactionShareSummaryModel? ShareSummary { get; set; }
}

public sealed class BudgetShareChargeLineModel
{
    public int Id { get; set; }
    public int ExpenseTransactionId { get; set; }
    [JsonConverter(typeof(SnowflakeUlongNullableJsonConverter))]
    public ulong? OwedByUserId { get; set; }
    public string OwedByLabel { get; set; } = "";
    public double Amount { get; set; }
    public double PaidAmount { get; set; }
    public double Remaining { get; set; }
    public string Status { get; set; } = "open";
    public string? Merchant { get; set; }
    public string? ExpenseDate { get; set; }
    public double ExpenseAmount { get; set; }
}

public sealed class BudgetSharePaymentLineModel
{
    public int ChargeId { get; set; }
    public int IncomeTransactionId { get; set; }
    public int ExpenseTransactionId { get; set; }
    public double Amount { get; set; }
    public string OwedByLabel { get; set; } = "";
    public string? Merchant { get; set; }
    public string? ExpenseDate { get; set; }
}

public sealed class BudgetTransactionShareSummaryModel
{
    public double Owed { get; set; }
    public double Received { get; set; }
    public double Remaining { get; set; }
    public List<BudgetShareChargeLineModel> Charges { get; set; } = new();
    public List<BudgetSharePaymentLineModel> Payments { get; set; } = new();
}

public sealed class BudgetSharesOverviewModel
{
    public double OutstandingTotal { get; set; }
    public int OutstandingPeopleCount { get; set; }
    public List<BudgetShareChargeLineModel> Open { get; set; } = new();
    public List<BudgetShareChargeLineModel> Reimbursed { get; set; } = new();
    public List<BudgetShareChargeLineModel> Ignored { get; set; } = new();
}

public sealed class BudgetShareChargeInput
{
    public int? Id { get; set; }
    [JsonConverter(typeof(SnowflakeUlongNullableJsonConverter))]
    public ulong? OwedByUserId { get; set; }
    public string? OwedByLabel { get; set; }
    public double Amount { get; set; }
}

public sealed class BudgetSharePaymentInput
{
    public int ChargeId { get; set; }
    public double Amount { get; set; }
}

public sealed class BudgetSummarySliceModel
{
    public string Key { get; set; } = "";
    public string Label { get; set; } = "";
    public double Total { get; set; }
    public double Percent { get; set; }
}

public sealed class BudgetMonthSummaryModel
{
    public string Month { get; set; } = "";
    public double TotalIncome { get; set; }
    public double TotalExpenses { get; set; }
    public double Net { get; set; }
    /// <summary>
    /// Household-wide net money moved into investment accounts this month (transfers in minus transfers
    /// out). Informational only: it is never part of <see cref="TotalExpenses"/>, <see cref="TotalIncome"/> or <see cref="Net"/>.
    /// Ignores the user/category filters.
    /// </summary>
    public double InvestedThisMonth { get; set; }
    /// <summary>Current value of all active investment accounts (0 when there are none).</summary>
    public double InvestmentBalance { get; set; }
}

/// <summary>One month-end point of the investment trend (all active investment accounts combined).</summary>
public sealed class BudgetInvestmentTrendPointModel
{
    public string Month { get; set; } = "";
    /// <summary>Combined value at the end of the month (sum of every effect dated up to and including the month).</summary>
    public double Value { get; set; }
    /// <summary>Money moved in during the month (transfers into investment accounts, opening balances).</summary>
    public double Contributed { get; set; }
    /// <summary>Money moved out during the month (transfers out of investment accounts).</summary>
    public double Withdrawn { get; set; }
    /// <summary>Change in value not explained by money moved: (value change) - (Contributed - Withdrawn).</summary>
    public double Gain { get; set; }
}

/// <summary>Result of recording an investment value update.</summary>
public sealed class BudgetInvestmentValueResult
{
    public int Id { get; set; }
    public int AccountId { get; set; }
    /// <summary>Signed change in value that was recorded (new total minus the previous balance).</summary>
    public double Delta { get; set; }
    /// <summary>The account balance after the update (equals the total that was entered).</summary>
    public double Balance { get; set; }
    public string AsOfDate { get; set; } = "";
}

public sealed class BudgetEnvelopeModel
{
    public int Id { get; set; }
    public string Month { get; set; } = "";
    public int CategoryId { get; set; }
    public string CategoryName { get; set; } = "";
    public double TargetAmount { get; set; }
    public double LeaveAmount { get; set; }
    public double ActualAmount { get; set; }
    public double Remaining { get; set; }
    public double PercentUsed { get; set; }
}

public sealed class BudgetMonthNoteModel
{
    public string Month { get; set; } = "";
    public string Note { get; set; } = "";
    public string? ClosedAt { get; set; }
    [JsonConverter(typeof(SnowflakeUlongNullableJsonConverter))]
    public ulong? ClosedBy { get; set; }
}

public sealed class BudgetGoalModel
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public double TargetAmount { get; set; }
    public double CurrentAmount { get; set; }
    public string? TargetDate { get; set; }
    public int? CategoryId { get; set; }
    public double PercentComplete { get; set; }
    public string? Color { get; set; }
}

public sealed class BudgetIncomePlanModel
{
    public string Month { get; set; } = "";
    public double PlannedAmount { get; set; }
    public double AllocatedEnvelopes { get; set; }
    public double AvailableToBudget { get; set; }
}

public sealed class BudgetForecastCategoryModel
{
    public int CategoryId { get; set; }
    public string CategoryName { get; set; } = "";
    public double MonthToDate { get; set; }
    public double ProjectedMonthEnd { get; set; }
    public double? EnvelopeTarget { get; set; }
}

public sealed class BudgetBillModel
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public double AmountEstimate { get; set; }
    public int DueDay { get; set; }
    public int? CategoryId { get; set; }
    public int? CalendarItemId { get; set; }
    public bool IsActive { get; set; }
    public string? Color { get; set; }
}

public sealed class BudgetRecurringModel
{
    public int Id { get; set; }
    public double Amount { get; set; }
    public string? AmountInput { get; set; }
    public int? CategoryId { get; set; }
    [JsonConverter(typeof(SnowflakeUlongJsonConverter))]
    public ulong SpentByUserId { get; set; }
    public string Cadence { get; set; } = "monthly";
    public string NextRunDate { get; set; } = "";
    public string? Note { get; set; }
    public string? Merchant { get; set; }
    public string Type { get; set; } = "expense";
    public bool IsActive { get; set; }
    public int? AccountId { get; set; }
}

public sealed class BudgetAuditEntryModel
{
    public int Id { get; set; }
    public string EntityType { get; set; } = "";
    public int EntityId { get; set; }
    [JsonConverter(typeof(SnowflakeUlongJsonConverter))]
    public ulong ActorUserId { get; set; }
    public string Action { get; set; } = "";
    public string? DataJson { get; set; }
    public string CreatedAt { get; set; } = "";
}

public sealed class BudgetTrendPointModel
{
    public string Month { get; set; } = "";
    public string Key { get; set; } = "";
    public string Label { get; set; } = "";
    public double Total { get; set; }
}

public sealed class BudgetTaxSummaryLineModel
{
    public int CategoryId { get; set; }
    public string CategoryName { get; set; } = "";
    public double Total { get; set; }
}

public sealed class BudgetNotificationItemModel
{
    public string Key { get; set; } = "";
    public string Kind { get; set; } = "";
    public string Message { get; set; } = "";
}

public sealed class BudgetExchangeRateModel
{
    public int Id { get; set; }
    public string FromCurrency { get; set; } = "";
    public string ToCurrency { get; set; } = "";
    public double Rate { get; set; }
    public string EffectiveDate { get; set; } = "";
}
