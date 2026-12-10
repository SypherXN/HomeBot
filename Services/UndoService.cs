using Microsoft.Data.Sqlite;
using System.Text.Json;

/// <summary>
/// Stores and retrieves user actions that can be reverted, and applies undo operations.
/// </summary>
public class UndoService
{
    private readonly DatabaseService _db;

    public UndoService(DatabaseService db)
    {
        _db = db;
    }

    /// <summary>
    /// Persists one undo action record.
    /// </summary>
    public void LogAction(ulong userId, string actionType, string entityType, int entityId, string data)
    {
        using var conn = _db.GetConnection();
        conn.Open();

        var cmd = conn.CreateCommand();

        cmd.CommandText = @"
            INSERT INTO ActionLog (UserId, ActionType, EntityType, EntityId, Data)
            VALUES ($userId, $actionType, $entityType, $entityId, $data)";

        cmd.Parameters.AddWithValue("$userId", (long)userId);
        cmd.Parameters.AddWithValue("$actionType", actionType);
        cmd.Parameters.AddWithValue("$entityType", entityType.Trim().ToLower());
        cmd.Parameters.AddWithValue("$entityId", entityId);

        cmd.Parameters.AddWithValue("$data", data is null ? "" : data.ToString());

        cmd.ExecuteNonQuery();
    }

    /// <summary>
    /// Returns the latest undo action for the specified user.
    /// </summary>
    public (string actionType, string entityType, int entityId, string data)? GetLastAction(ulong userId)
    {
        using var conn = _db.GetConnection();
        conn.Open();

        var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            SELECT ActionType, EntityType, EntityId, Data
            FROM ActionLog
            WHERE UserId = $userId
            ORDER BY Id DESC
            LIMIT 1";

        cmd.Parameters.AddWithValue("$userId", (long)userId);

        using var reader = cmd.ExecuteReader();

        if (!reader.Read())
            return null;

        return (
            reader.GetString(0),
            reader.GetString(1),
            reader.GetInt32(2),
            reader.GetString(3)
        );
    }

    /// <summary>
    /// Deletes the most recent undo action for the specified user.
    /// </summary>
    public void DeleteLastAction(ulong userId)
    {
        using var conn = _db.GetConnection();
        conn.Open();

        var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            DELETE FROM ActionLog
            WHERE Id = (
                SELECT Id FROM ActionLog
                WHERE UserId = $userId
                ORDER BY Id DESC
                LIMIT 1
            )";

        cmd.Parameters.AddWithValue("$userId", (long)userId);
        cmd.ExecuteNonQuery();
    }

    /// <summary>
    /// Reverts the last undoable action for the user, or returns a structured failure.
    /// </summary>
    public UndoApplyResult ApplyLastUndo(ulong userId)
    {
        // One connection, one IMMEDIATE transaction: the history row is selected, reversed
        // and deleted by its own Id inside the same write transaction. A second undo (or any
        // other writer) therefore cannot slip between selection and deletion, and a failure
        // anywhere — including the history delete — rolls the reversal back instead of
        // reversing data while leaving (or losing) a mismatched history row.
        using var conn = _db.GetConnection();
        SqliteTransaction? tx = null;

        try
        {
            conn.Open();
            tx = conn.BeginTransaction(deferred: false);

            var result = ReverseLastAction(conn, tx, userId);

            if (!result.IsSuccess)
            {
                RollBackQuietly(tx);
                return result;
            }

            tx.Commit();
            return result;
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode is 5 or 6) // SQLITE_BUSY / SQLITE_LOCKED
        {
            RollBackQuietly(tx);
            return UndoApplyResult.Fail("❌ Database is busy, please try again.");
        }
        catch (Exception)
        {
            RollBackQuietly(tx);
            return UndoApplyResult.Fail("❌ Undo failed.");
        }
        finally
        {
            // A cleanup error must not replace the structured result chosen above.
            try { tx?.Dispose(); } catch (Exception) { }
        }
    }

    /// <summary>
    /// Selects the user's latest history row inside <paramref name="tx"/>, reverses it and
    /// deletes that exact row. The caller commits only when this returns success.
    /// </summary>
    private static UndoApplyResult ReverseLastAction(SqliteConnection conn, SqliteTransaction tx, ulong userId)
    {
        var action = GetLastActionRow(conn, tx, userId);

        if (action == null)
            return UndoApplyResult.NothingToUndo();

        var (logId, type, entityRaw, id, data) = action.Value;
        var entity = entityRaw.Trim().ToLower();
        var applied = false;

        // Every statement below must enlist in the outer transaction.
        SqliteCommand NewCommand()
        {
            var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            return cmd;
        }

            if (entity == "buy")
            {
                if (type == "delete")
                {
                    var item = JsonSerializer.Deserialize<BuyUndoModel>(data);

                    if (item == null)
                        return UndoApplyResult.Fail("❌ Failed to restore buy item.");

                    var cmd = NewCommand();
                    cmd.CommandText = @"
                        INSERT INTO BuyItems
                        (Id, Name, Quantity, Store, AssignedTo, Tags, Notes, CreatedBy, PurchasedBy, Status)
                        VALUES
                        ($id, $name, $quantity, $store, $assignedTo, $tags, $notes, $createdBy, $purchasedBy, $status)";

                    cmd.Parameters.AddWithValue("$id", id);
                    cmd.Parameters.AddWithValue("$name", item.Name);
                    cmd.Parameters.AddWithValue("$quantity", item.Quantity);
                    cmd.Parameters.AddWithValue("$store", item.Store);
                    cmd.Parameters.AddWithValue("$tags", item.Tags);
                    cmd.Parameters.AddWithValue("$notes", item.Notes);
                    cmd.Parameters.AddWithValue("$status", item.Status);

                    if (item.AssignedTo.HasValue)
                        cmd.Parameters.AddWithValue("$assignedTo", (long)item.AssignedTo.Value);
                    else
                        cmd.Parameters.AddWithValue("$assignedTo", DBNull.Value);

                    if (item.CreatedBy.HasValue)
                        cmd.Parameters.AddWithValue("$createdBy", (long)item.CreatedBy.Value);
                    else
                        cmd.Parameters.AddWithValue("$createdBy", DBNull.Value);

                    if (item.PurchasedBy.HasValue)
                        cmd.Parameters.AddWithValue("$purchasedBy", (long)item.PurchasedBy.Value);
                    else
                        cmd.Parameters.AddWithValue("$purchasedBy", DBNull.Value);

                    cmd.ExecuteNonQuery();
                    applied = true;
                }
                else if (type == "complete")
                {
                    var cmd = NewCommand();
                    cmd.CommandText = @"
                        UPDATE BuyItems 
                        SET Status = 'active', PurchasedBy = NULL 
                        WHERE Id = $id";

                    cmd.Parameters.AddWithValue("$id", id);
                    cmd.ExecuteNonQuery();
                    applied = true;
                }
            }
            else if (entity == "wishlist")
            {
                if (type == "delete")
                {
                    var item = JsonSerializer.Deserialize<WishlistUndoModel>(data);

                    if (item == null)
                        return UndoApplyResult.Fail("❌ Failed to restore item.");

                    var cmd = NewCommand();
                    cmd.CommandText = @"
                        INSERT INTO WishlistItems 
                        (Id, Name, Owner, Price, Link, Description, Notes, Priority, Tags, PurchasedBy, Status)
                        VALUES ($id, $name, $owner, $price, $link, $desc, $notes, $priority, $tags, $purchasedBy, $status)";

                    cmd.Parameters.AddWithValue("$id", id);
                    cmd.Parameters.AddWithValue("$name", item.Name);
                    cmd.Parameters.AddWithValue("$owner", (long)item.Owner);
                    cmd.Parameters.AddWithValue("$price", item.Price);
                    cmd.Parameters.AddWithValue("$link", item.Link);
                    cmd.Parameters.AddWithValue("$desc", item.Description);
                    cmd.Parameters.AddWithValue("$notes", item.Notes);
                    cmd.Parameters.AddWithValue("$priority", item.Priority);
                    cmd.Parameters.AddWithValue("$tags", item.Tags);
                    cmd.Parameters.AddWithValue("$status", item.Status);

                    if (item.PurchasedBy == null)
                        cmd.Parameters.AddWithValue("$purchasedBy", DBNull.Value);
                    else
                        cmd.Parameters.AddWithValue("$purchasedBy", (long)item.PurchasedBy.Value);

                    cmd.ExecuteNonQuery();
                    applied = true;
                }
                else if (type == "complete")
                {
                    var previous = JsonSerializer.Deserialize<WishlistCompleteUndoModel>(data);

                    if (previous == null)
                        return UndoApplyResult.Fail("❌ Failed to undo complete.");

                    var cmd = NewCommand();
                    cmd.CommandText = @"
                        UPDATE WishlistItems 
                        SET Status = $status, PurchasedBy = $purchasedBy 
                        WHERE Id = $id";

                    cmd.Parameters.AddWithValue("$id", id);
                    cmd.Parameters.AddWithValue("$status", previous.Status);

                    if (previous.PurchasedBy == null)
                        cmd.Parameters.AddWithValue("$purchasedBy", DBNull.Value);
                    else
                        cmd.Parameters.AddWithValue("$purchasedBy", (long)previous.PurchasedBy);

                    cmd.ExecuteNonQuery();
                    applied = true;
                }
            }
            else if (entity == "money")
            {
                if (type == "delete")
                {
                    var item = JsonSerializer.Deserialize<MoneyUndoModel>(data);

                    if (item == null)
                        return UndoApplyResult.Fail("❌ Failed to restore transaction.");

                    var cmd = NewCommand();
                    cmd.CommandText = @"
                        INSERT INTO Transactions 
                        (Id, Name, Description, Notes, Amount, AmountInput, PaidBy, OwedBy, Type, CreatedAt)
                        VALUES ($id, $name, $desc, $notes, $amount, $input, $paidBy, $owedBy, $type, CURRENT_TIMESTAMP)";

                    cmd.Parameters.AddWithValue("$id", id);
                    cmd.Parameters.AddWithValue("$name", item.Name);
                    cmd.Parameters.AddWithValue("$desc", item.Description);
                    cmd.Parameters.AddWithValue("$notes", item.Notes);
                    cmd.Parameters.AddWithValue("$amount", item.Amount);
                    cmd.Parameters.AddWithValue("$input", item.AmountInput);
                    cmd.Parameters.AddWithValue("$paidBy", (long)item.PaidBy);
                    cmd.Parameters.AddWithValue("$owedBy", (long)item.OwedBy);
                    cmd.Parameters.AddWithValue("$type", item.Type);

                    cmd.ExecuteNonQuery();
                    applied = true;
                }
                else if (type == "create")
                {
                    var cmd = NewCommand();
                    cmd.CommandText = "DELETE FROM Transactions WHERE Id = $id";
                    cmd.Parameters.AddWithValue("$id", id);

                    cmd.ExecuteNonQuery();
                    applied = true;
                }
            }
            else if (entity == "budget")
            {
                if (type == "delete")
                {
                    var item = JsonSerializer.Deserialize<BudgetTransactionListItemModel>(data);
                    if (item == null)
                        return UndoApplyResult.Fail("❌ Failed to restore budget transaction.");

                    var defaultAccountId = BudgetAccountBalance.ResolveDefaultAccountId(conn, tx);
                    var validationError = BudgetAccountBalance.ValidateRestore(conn, tx, item, defaultAccountId);
                    if (validationError != null)
                        return UndoApplyResult.Fail(validationError);

                    var cmd = NewCommand();
                    cmd.CommandText = @"
                        INSERT INTO BudgetTransactions
                        (Id, Type, Amount, AmountInput, CategoryId, SpentByUserId, AccountId, TransferToAccountId,
                         TransferToAmount, Note, ReceiptUrl, Merchant, TransactionDate, ClearedAt, IsPending, Currency, ExchangeRateToHome)
                        VALUES ($id, $type, $amt, $input, $cat, $user, $acc, $xfer, $toAmt, $note, $receipt, $merchant, $date,
                                $cleared, $pend, $cur, $rate)";
                    cmd.Parameters.AddWithValue("$id", id);
                    cmd.Parameters.AddWithValue("$type", item.Type);
                    cmd.Parameters.AddWithValue("$amt", item.Amount);
                    cmd.Parameters.AddWithValue("$input", (object?)item.AmountInput ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("$cat", (object?)item.CategoryId ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("$user", (long)item.SpentByUserId);
                    cmd.Parameters.AddWithValue("$acc", (object?)item.AccountId ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("$xfer", (object?)item.TransferToAccountId ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("$toAmt", item.TransferToAmount is > 0 ? item.TransferToAmount.Value : DBNull.Value);
                    cmd.Parameters.AddWithValue("$note", (object?)item.Note ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("$receipt", (object?)item.ReceiptUrl ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("$merchant", (object?)item.Merchant ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("$date", item.TransactionDate);
                    cmd.Parameters.AddWithValue("$cleared", (object?)item.ClearedAt ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("$pend", item.IsPending ? 1 : 0);
                    cmd.Parameters.AddWithValue("$cur", item.Currency);
                    cmd.Parameters.AddWithValue("$rate", item.ExchangeRateToHome);
                    cmd.ExecuteNonQuery();

                    BudgetAccountBalance.ApplyTransaction(conn, tx, item, defaultAccountId);
                    applied = true;
                }
                else if (type == "create")
                {
                    if (BudgetAccountBalance.TryLoadTransaction(conn, id, out var existing, tx))
                    {
                        var defaultAccountId = ResolveDefaultAccountId(conn, tx);
                        BudgetAccountBalance.RevertTransaction(conn, tx, existing, defaultAccountId);
                    }

                    var cmd = NewCommand();
                    cmd.CommandText = "DELETE FROM BudgetTransactions WHERE Id = $id";
                    cmd.Parameters.AddWithValue("$id", id);
                    cmd.ExecuteNonQuery();
                    applied = true;
                }
            }
            else if (entity == "calendar")
            {
                if (type == "delete")
                {
                    var item = JsonSerializer.Deserialize<CalendarDeleteUndoModel>(data);
                    if (item == null)
                        return UndoApplyResult.Fail("❌ Failed to restore calendar item.");

                    var cmd = NewCommand();
                    cmd.CommandText = @"
                        INSERT INTO CalendarItems
                        (Id, Title, Type, StartDateTime, EndDateTime, AllDay, AssignedTo, Description, Notes, Link, ReminderOffset, Recurrence, Timezone, Status)
                        VALUES ($id, $title, $type, $start, $end, $allDay, $assigned, $desc, $notes, $link, $reminder, $recurrence, $timezone, $status)";

                    cmd.Parameters.AddWithValue("$id", id);
                    cmd.Parameters.AddWithValue("$title", item.Title);
                    cmd.Parameters.AddWithValue("$type", item.Type);
                    cmd.Parameters.AddWithValue("$start", item.Start);
                    cmd.Parameters.AddWithValue("$end", item.End);
                    cmd.Parameters.AddWithValue("$allDay", item.AllDay);

                    if (item.Assigned == null)
                        cmd.Parameters.AddWithValue("$assigned", DBNull.Value);
                    else
                        cmd.Parameters.AddWithValue("$assigned", (long)item.Assigned.Value);

                    cmd.Parameters.AddWithValue("$desc", item.Description);
                    cmd.Parameters.AddWithValue("$notes", item.Notes);
                    cmd.Parameters.AddWithValue("$link", item.Link);
                    cmd.Parameters.AddWithValue("$reminder", item.ReminderOffset);
                    cmd.Parameters.AddWithValue("$recurrence", item.Recurrence);
                    cmd.Parameters.AddWithValue("$timezone", item.Timezone);
                    cmd.Parameters.AddWithValue("$status", item.Status);

                    cmd.ExecuteNonQuery();
                    applied = true;
                }
                else if (type == "complete")
                {
                    var prev = JsonSerializer.Deserialize<CalendarCompleteUndoModel>(data);
                    if (prev == null)
                        return UndoApplyResult.Fail("❌ Failed to undo calendar complete.");

                    var cmd = NewCommand();
                    cmd.CommandText = @"
                        UPDATE CalendarItems
                        SET Status = $status
                        WHERE Id = $id";

                    cmd.Parameters.AddWithValue("$id", id);
                    cmd.Parameters.AddWithValue("$status", prev.Status);

                    cmd.ExecuteNonQuery();
                    applied = true;
                }
            }
            else if (entity == "calendar_rec_ex")
            {
                if (type == "create")
                {
                    var cmd = NewCommand();
                    cmd.CommandText = "DELETE FROM CalendarRecurrenceExceptions WHERE Id = $id";
                    cmd.Parameters.AddWithValue("$id", id);
                    cmd.ExecuteNonQuery();
                    applied = true;
                }
                else if (type == "update")
                {
                    var prev = JsonSerializer.Deserialize<RecurrenceExceptionUndoModel>(data);
                    if (prev == null)
                        return UndoApplyResult.Fail("❌ Failed to undo recurrence exception change.");

                    var cmd = NewCommand();
                    cmd.CommandText = @"
                        UPDATE CalendarRecurrenceExceptions
                        SET CalendarItemId = $cid,
                            InstanceStartUtc = $iso,
                            ExceptionKind = $kind,
                            OverrideTitle = $title,
                            OverrideDescription = $desc,
                            OverrideNotes = $notes,
                            OverrideLink = $link,
                            OverrideInstanceStartUtc = $os,
                            OverrideInstanceEndUtc = $oe,
                            InstanceCompleted = $ic
                        WHERE Id = $id";
                    cmd.Parameters.AddWithValue("$id", prev.Id);
                    cmd.Parameters.AddWithValue("$cid", prev.CalendarItemId);
                    cmd.Parameters.AddWithValue("$iso", prev.InstanceStartUtc);
                    cmd.Parameters.AddWithValue("$kind", prev.ExceptionKind);
                    cmd.Parameters.AddWithValue("$title", string.IsNullOrEmpty(prev.OverrideTitle) ? DBNull.Value : prev.OverrideTitle);
                    cmd.Parameters.AddWithValue("$desc", string.IsNullOrEmpty(prev.OverrideDescription) ? DBNull.Value : prev.OverrideDescription);
                    cmd.Parameters.AddWithValue("$notes", string.IsNullOrEmpty(prev.OverrideNotes) ? DBNull.Value : prev.OverrideNotes);
                    cmd.Parameters.AddWithValue("$link", string.IsNullOrEmpty(prev.OverrideLink) ? DBNull.Value : prev.OverrideLink);
                    cmd.Parameters.AddWithValue("$os", string.IsNullOrEmpty(prev.OverrideInstanceStartUtc) ? DBNull.Value : prev.OverrideInstanceStartUtc);
                    cmd.Parameters.AddWithValue("$oe", string.IsNullOrEmpty(prev.OverrideInstanceEndUtc) ? DBNull.Value : prev.OverrideInstanceEndUtc);
                    cmd.Parameters.AddWithValue("$ic", prev.InstanceCompleted);
                    cmd.ExecuteNonQuery();
                    applied = true;
                }
                else if (type == "delete")
                {
                    var prev = JsonSerializer.Deserialize<RecurrenceExceptionUndoModel>(data);
                    if (prev == null)
                        return UndoApplyResult.Fail("❌ Failed to restore recurrence exception.");

                    var cmd = NewCommand();
                    cmd.CommandText = @"
                        INSERT INTO CalendarRecurrenceExceptions
                        (Id, CalendarItemId, InstanceStartUtc, ExceptionKind, OverrideTitle, OverrideDescription, OverrideNotes, OverrideLink,
                         OverrideInstanceStartUtc, OverrideInstanceEndUtc, InstanceCompleted)
                        VALUES ($id, $cid, $iso, $kind, $title, $desc, $notes, $link, $os, $oe, $ic)";
                    cmd.Parameters.AddWithValue("$id", prev.Id);
                    cmd.Parameters.AddWithValue("$cid", prev.CalendarItemId);
                    cmd.Parameters.AddWithValue("$iso", prev.InstanceStartUtc);
                    cmd.Parameters.AddWithValue("$kind", prev.ExceptionKind);
                    cmd.Parameters.AddWithValue("$title", string.IsNullOrEmpty(prev.OverrideTitle) ? DBNull.Value : prev.OverrideTitle);
                    cmd.Parameters.AddWithValue("$desc", string.IsNullOrEmpty(prev.OverrideDescription) ? DBNull.Value : prev.OverrideDescription);
                    cmd.Parameters.AddWithValue("$notes", string.IsNullOrEmpty(prev.OverrideNotes) ? DBNull.Value : prev.OverrideNotes);
                    cmd.Parameters.AddWithValue("$link", string.IsNullOrEmpty(prev.OverrideLink) ? DBNull.Value : prev.OverrideLink);
                    cmd.Parameters.AddWithValue("$os", string.IsNullOrEmpty(prev.OverrideInstanceStartUtc) ? DBNull.Value : prev.OverrideInstanceStartUtc);
                    cmd.Parameters.AddWithValue("$oe", string.IsNullOrEmpty(prev.OverrideInstanceEndUtc) ? DBNull.Value : prev.OverrideInstanceEndUtc);
                    cmd.Parameters.AddWithValue("$ic", prev.InstanceCompleted);
                    cmd.ExecuteNonQuery();
                    applied = true;
                }
            }

        if (!applied)
            return UndoApplyResult.Fail("❌ Nothing to undo for that action.");

        // Consume the exact row that was reversed, still inside the same transaction.
        var delete = NewCommand();
        delete.CommandText = "DELETE FROM ActionLog WHERE Id = $id";
        delete.Parameters.AddWithValue("$id", logId);
        if (delete.ExecuteNonQuery() != 1)
            return UndoApplyResult.Fail("❌ Undo failed.");

        return UndoApplyResult.Ok();
    }

    /// <summary>
    /// Reads the user's latest history row (including its Id) on an already-open transaction.
    /// </summary>
    private static (int logId, string actionType, string entityType, int entityId, string data)? GetLastActionRow(
        SqliteConnection conn, SqliteTransaction tx, ulong userId)
    {
        var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = @"
            SELECT Id, ActionType, EntityType, EntityId, Data
            FROM ActionLog
            WHERE UserId = $userId
            ORDER BY Id DESC
            LIMIT 1";

        cmd.Parameters.AddWithValue("$userId", (long)userId);

        using var reader = cmd.ExecuteReader();

        if (!reader.Read())
            return null;

        return (
            reader.GetInt32(0),
            reader.GetString(1),
            reader.GetString(2),
            reader.GetInt32(3),
            reader.GetString(4)
        );
    }

    /// <summary>
    /// Transaction-enlisting copy of <see cref="BudgetAccountBalance.ResolveDefaultAccountId"/>;
    /// the shared helper does not take a transaction.
    /// </summary>
    private static int ResolveDefaultAccountId(SqliteConnection conn, SqliteTransaction tx)
    {
        var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText =
            $"SELECT Id FROM BudgetAccounts WHERE IsActive=1 AND {BudgetAccountBalance.NotInvestmentAccountSql} ORDER BY Id LIMIT 1";
        var v = cmd.ExecuteScalar();
        if (v == null)
        {
            cmd.CommandText =
                $"SELECT Id FROM BudgetAccounts WHERE {BudgetAccountBalance.NotInvestmentAccountSql} ORDER BY Id LIMIT 1";
            v = cmd.ExecuteScalar();
        }

        return v == null ? 1 : Convert.ToInt32(v);
    }

    /// <summary>
    /// Rolls back without letting a cleanup error escape and replace the failure being reported.
    /// </summary>
    private static void RollBackQuietly(SqliteTransaction? tx)
    {
        try
        {
            tx?.Rollback();
        }
        catch (Exception)
        {
            // Nothing useful left to do; Dispose still releases the transaction.
        }
    }
}
