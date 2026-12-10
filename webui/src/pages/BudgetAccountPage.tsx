import { useCallback, useEffect, useMemo, useRef, useState } from "react";
import { Link, useParams } from "react-router-dom";
import { useAuth } from "../auth/AuthContext";
import { useHorizontalSwipe } from "../hooks/useHorizontalSwipe";
import { validActorId } from "../lib/validation";
import { formatMoney, formatMonthLong, formatSignedMoney } from "../lib/budgetMoney";
import { accountTypeLabel, isInvestmentAccount } from "../lib/budgetAccounts";
import { budgetDayLabel, groupBudgetTransactionsByDay } from "../lib/budgetLedger";
import { titleCase } from "../lib/titleCase";
import {
  deleteBudgetTransaction,
  getBudgetAccounts,
  getBudgetCategories,
  getBudgetTransactions,
  type BudgetAccount,
  type BudgetCategory,
  type BudgetTransactionListItem,
} from "../api";
import BudgetTransactionEditModal from "./budget/BudgetTransactionEditModal";
import BudgetLedgerRow from "./budget/BudgetLedgerRow";
import BudgetInvestmentValueForm from "./budget/BudgetInvestmentValueForm";
import ConfirmDialog from "../components/ConfirmDialog";
import { useUndoToast } from "../hooks/useUndoToast";
import { useGuildRoster } from "../hooks/GuildRosterContext";

function currentMonth(): string {
  const d = new Date();
  return `${d.getFullYear()}-${String(d.getMonth() + 1).padStart(2, "0")}`;
}

function shiftMonth(ym: string, delta: number): string {
  const [y, m] = ym.split("-").map(Number);
  const d = new Date(y, m - 1 + delta, 1);
  return `${d.getFullYear()}-${String(d.getMonth() + 1).padStart(2, "0")}`;
}

function getRowLabel(row: BudgetTransactionListItem): string {
  if (row.type === "valuation") return "Value update";
  return titleCase(row.categoryName ?? row.type);
}

/** Deep page for one account: balance header + that account's ledger. */
export default function BudgetAccountPage() {
  const { accountId } = useParams<{ accountId: string }>();
  const { token, actorUserId } = useAuth();
  const tok = token.trim();
  const actor = validActorId(actorUserId) ? actorUserId.trim() : "";
  const roster = useGuildRoster();
  const undoToast = useUndoToast();

  const [account, setAccount] = useState<BudgetAccount | null>(null);
  const [categories, setCategories] = useState<BudgetCategory[]>([]);
  const [items, setItems] = useState<BudgetTransactionListItem[]>([]);
  const [page, setPage] = useState(0);
  const [hasNext, setHasNext] = useState(false);
  const [month, setMonth] = useState(currentMonth);
  const [editTx, setEditTx] = useState<BudgetTransactionListItem | null>(null);
  const [deleteTarget, setDeleteTarget] = useState<BudgetTransactionListItem | null>(null);
  const [deleteBusy, setDeleteBusy] = useState(false);
  const [accounts, setAccounts] = useState<BudgetAccount[]>([]);
  const [itemsMonth, setItemsMonth] = useState<string | null>(null);
  const [loading, setLoading] = useState(false);
  const [loadingMore, setLoadingMore] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const loadSeqRef = useRef(0);
  const loadingRef = useRef(false);
  const loadingMoreRef = useRef(false);

  const swipe = useHorizontalSwipe((dir) => setMonth((m) => shiftMonth(m, dir)));

  const load = useCallback(async () => {
    if (!tok || !accountId) return;
    const seq = ++loadSeqRef.current;
    loadingRef.current = true;
    setLoading(true);
    loadingMoreRef.current = false;
    setLoadingMore(false);
    setHasNext(false);
    setError(null);
    try {
      const [accts, cats, txs] = await Promise.all([
        getBudgetAccounts(tok, true),
        getBudgetCategories(tok),
        getBudgetTransactions(tok, 0, { month, accountId }),
      ]);
      if (seq !== loadSeqRef.current) return;
      setAccounts(accts);
      setAccount(accts.find((a) => String(a.id) === accountId) ?? null);
      setCategories(cats);
      setItems(txs.items);
      setItemsMonth(month);
      setHasNext(txs.hasNext);
      setPage(0);
    } catch (e) {
      if (seq !== loadSeqRef.current) return;
      setError(e instanceof Error ? e.message : String(e));
    } finally {
      if (seq === loadSeqRef.current) {
        loadingRef.current = false;
        setLoading(false);
      }
    }
  }, [tok, accountId, month]);

  useEffect(() => {
    void load();
  }, [load]);

  async function loadMore() {
    if (!hasNext || loadingRef.current || loadingMoreRef.current) return;
    loadingMoreRef.current = true;
    setLoadingMore(true);
    const seq = loadSeqRef.current;
    const next = page + 1;
    try {
      const txs = await getBudgetTransactions(tok, next, { month, accountId });
      if (seq !== loadSeqRef.current) return;
      setItems((prev) => [...prev, ...txs.items]);
      setItemsMonth(month);
      setHasNext(txs.hasNext);
      setPage(next);
    } catch (e) {
      if (seq === loadSeqRef.current) {
        setError(e instanceof Error ? e.message : String(e));
      }
    } finally {
      if (seq === loadSeqRef.current) {
        loadingMoreRef.current = false;
        setLoadingMore(false);
      }
    }
  }

  const utilization = useMemo(() => {
    if (!account || account.accountType !== "credit" || !account.creditLimit || account.creditLimit <= 0)
      return null;
    return Math.min(100, (Math.abs(Math.min(0, account.currentBalance)) / account.creditLimit) * 100);
  }, [account]);

  const groups = useMemo(() => groupBudgetTransactionsByDay(items), [items]);
  const categoryColorByName = useMemo(
    () => new Map(categories.map((c) => [c.name.toLowerCase(), c.color] as const)),
    [categories]
  );
  const accountNameById = useMemo(() => new Map(accounts.map((a) => [a.id, a.name])), [accounts]);
  const isInvestment = account != null && isInvestmentAccount(account);
  const lastValuation = useMemo(() => {
    const rows = items.filter((r) => r.type === "valuation");
    return rows.reduce<BudgetTransactionListItem | null>((latest, row) => {
      if (!latest) return row;
      const rowDay = row.transactionDate?.slice(0, 10) ?? "";
      const latestDay = latest.transactionDate?.slice(0, 10) ?? "";
      if (rowDay !== latestDay) {
        return rowDay > latestDay ? row : latest;
      }
      // Two updates on one day: the later insert (higher id) is the current value.
      return row.id > latest.id ? row : latest;
    }, null);
  }, [items]);

  async function confirmDelete() {
    if (!tok || !actor || !deleteTarget) return;
    setDeleteBusy(true);
    try {
      await deleteBudgetTransaction(tok, actor, deleteTarget.id);
      undoToast(
        `Deleted ${getRowLabel(deleteTarget)} $${formatMoney(deleteTarget.amount)}`,
        () => void load()
      );
      setDeleteTarget(null);
      await load();
    } catch (e) {
      setError(e instanceof Error ? e.message : String(e));
    } finally {
      setDeleteBusy(false);
    }
  }

  if (!tok) return <div className="hb-card p-6 text-slate-300">Sign in via Settings to use Budget.</div>;

  return (
    <div className="space-y-6" {...swipe}>
      <header className="flex flex-wrap items-center justify-between gap-3">
        <div>
          <p className="text-sm text-slate-400">
            <Link to="/budget" className="text-blue-400 hover:underline">
              Budget
            </Link>
            {" / "}
            {account?.name ?? "Account"}
          </p>
          <h1 className="mt-1 text-3xl font-semibold text-white">{account?.name ?? "Account"}</h1>
          {account && (
            <p className="mt-1 text-xs text-slate-500">
              {accountTypeLabel(account.accountType)} account
              {isInvestment ? " · update its total value now and then" : ""}
            </p>
          )}
        </div>
        {account && (
          <div className="text-right">
            <p className={`text-2xl font-semibold ${account.currentBalance < 0 ? "text-red-300" : "text-white"}`}>
              {account.currentBalance < 0 ? "−" : ""}${formatMoney(Math.abs(account.currentBalance))}
            </p>
            {utilization != null && (
              <p className="text-xs text-slate-500">
                {utilization.toFixed(0)}% of ${formatMoney(account.creditLimit!)} limit
              </p>
            )}
            {isInvestment && lastValuation && (
              <p className="text-xs text-slate-500">
                {formatSignedMoney(lastValuation.amount)} · updated{" "}
                {budgetDayLabel(lastValuation.transactionDate?.slice(0, 10) || "undated")}
              </p>
            )}
          </div>
        )}
      </header>

      {account && isInvestment && actor && (
        <BudgetInvestmentValueForm
          token={tok}
          actor={actor}
          account={account}
          onSaved={async (asOfDate) => {
            const m = asOfDate.slice(0, 7);
            if (m && m !== month) {
              setMonth(m);
              return;
            }
            await load();
          }}
        />
      )}

      {error && <div className="rounded-lg border border-red-900/50 bg-red-950/40 px-4 py-3 text-sm text-red-200">{error}</div>}

      <div className="flex items-center gap-2">
        <button type="button" onClick={() => setMonth((m) => shiftMonth(m, -1))} className="rounded-lg hb-btn-soft px-2.5 py-2 text-slate-300">
          ‹
        </button>
        <span className="text-sm text-slate-300">{formatMonthLong(month)}</span>
        <button type="button" onClick={() => setMonth((m) => shiftMonth(m, 1))} className="rounded-lg hb-btn-soft px-2.5 py-2 text-slate-300">
          ›
        </button>
      </div>

      <section className="hb-card overflow-hidden">
        {itemsMonth !== month ? (
          <p className="p-4 text-sm text-slate-500">
            {error ? "Couldn't load this month's transactions." : "Loading…"}
          </p>
        ) : items.length === 0 ? (
          <p className="p-4 text-sm text-slate-500">No transactions for {formatMonthLong(month)} on this account.</p>
        ) : (
          groups.map((group) => (
            <div key={group.day} className="border-t border-slate-800/80 first:border-t-0">
              <div className="flex items-baseline justify-between px-4 pb-1 pt-3">
                <h3 className="text-[11px] font-semibold uppercase tracking-[0.16em] text-slate-500">
                  {budgetDayLabel(group.day)}
                </h3>
              </div>
              <ul>
                {group.rows.map((row) => (
                  <li key={row.id}>
                    <BudgetLedgerRow
                      row={row}
                      actor={actor}
                      roster={roster}
                      categoryColor={
                        row.categoryName ? categoryColorByName.get(row.categoryName.toLowerCase()) : undefined
                      }
                      accountName={row.accountId != null ? accountNameById.get(row.accountId) : account?.name}
                      transferToName={
                        row.transferToAccountId != null ? accountNameById.get(row.transferToAccountId) : null
                      }
                      onEdit={() => setEditTx(row)}
                      onDelete={() => setDeleteTarget(row)}
                    />
                  </li>
                ))}
              </ul>
            </div>
          ))
        )}
        {itemsMonth === month && hasNext && (
          <button
            type="button"
            disabled={loading || loadingMore}
            onClick={() => void loadMore()}
            className="m-4 mt-0 w-[calc(100%-2rem)] rounded-lg hb-btn-soft px-4 py-2 text-sm text-slate-200 disabled:opacity-50"
          >
            {loadingMore ? "Loading…" : "Load more"}
          </button>
        )}
      </section>

      <BudgetTransactionEditModal
        open={editTx != null}
        row={editTx}
        token={tok}
        actor={actor}
        categories={categories}
        accounts={accounts}
        roster={roster}
        onClose={() => setEditTx(null)}
        onSaved={load}
      />

      <ConfirmDialog
        open={deleteTarget != null}
        title="Delete this transaction?"
        danger
        busy={deleteBusy}
        confirmLabel="Delete"
        body={
          deleteTarget ? (
            <p>
              {getRowLabel(deleteTarget)} — ${formatMoney(deleteTarget.amount)}
              {deleteTarget.merchant ? ` at ${deleteTarget.merchant}` : ""}. You can undo right after.
            </p>
          ) : null
        }
        onConfirm={confirmDelete}
        onCancel={() => setDeleteTarget(null)}
      />
    </div>
  );
}
