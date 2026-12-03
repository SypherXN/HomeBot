import { useCallback, useEffect, useState } from "react";
import { useSubmitLock } from "../../lib/useSubmitLock";
import {
  getBudgetAccounts,
  patchBudgetAccount,
  postBudgetAccount,
  postBudgetTransfer,
  putBudgetAccountOrder,
  type BudgetAccount,
} from "../../api";
import { defaultTransactionDateForMonth } from "../../lib/budgetTransactionDate";
import { accountTypeLabel } from "../../lib/budgetAccounts";
import AccountReorderList from "./AccountReorderList";
import AccountSelect from "./AccountSelect";
import TransferAmountFields from "./TransferAmountFields";
import BudgetOpeningBalanceWizard from "./BudgetOpeningBalanceWizard";
import ColorSwatchPicker from "./ColorSwatchPicker";

function formatMoney(n: number): string {
  return n.toLocaleString(undefined, { minimumFractionDigits: 2, maximumFractionDigits: 2 });
}

type Props = {
  token: string;
  actor: string;
  month: string;
  accounts: BudgetAccount[];
  onSaved: () => Promise<void>;
};

export default function BudgetAccountsPanel({
  token,
  actor,
  month,
  accounts: accountsProp,
  onSaved,
}: Props) {
  const [showArchived, setShowArchived] = useState(false);
  const [accounts, setAccounts] = useState(accountsProp);
  const [newName, setNewName] = useState("");
  const [newType, setNewType] = useState("checking");
  const [newCurrency, setNewCurrency] = useState("USD");
  const [newColor, setNewColor] = useState("");
  const [newLimit, setNewLimit] = useState("");
  const [editId, setEditId] = useState<number | null>(null);
  const [editName, setEditName] = useState("");
  const [editType, setEditType] = useState("checking");
  const [editCurrency, setEditCurrency] = useState("USD");
  const [editColor, setEditColor] = useState("");
  const [editLimit, setEditLimit] = useState("");
  const [xferFrom, setXferFrom] = useState("");
  const [xferTo, setXferTo] = useState("");
  const [xferAmount, setXferAmount] = useState("");
  const [xferToAmount, setXferToAmount] = useState("");
  const [xferNote, setXferNote] = useState("");
  const [xferDate, setXferDate] = useState(() => defaultTransactionDateForMonth(month));
  const [busy, setBusy] = useState(false);
  const transferSave = useSubmitLock();
  const [colorEditId, setColorEditId] = useState<number | null>(null);
  const [colorBusyId, setColorBusyId] = useState<number | null>(null);
  const [error, setError] = useState<string | null>(null);

  const reloadAccounts = useCallback(async () => {
    const list = await getBudgetAccounts(token, showArchived);
    setAccounts(list);
  }, [token, showArchived]);

  useEffect(() => {
    setAccounts(accountsProp);
  }, [accountsProp]);

  useEffect(() => {
    void reloadAccounts();
  }, [reloadAccounts]);

  useEffect(() => {
    setXferDate(defaultTransactionDateForMonth(month));
  }, [month]);

  const activeAccounts = accounts.filter((a) => a.isActive !== false);
  const showOpeningWizard = activeAccounts.length > 0;
  const canReorder = Boolean(actor) && accounts.length > 1 && editId == null;

  async function persistOrder(next: BudgetAccount[]) {
    const prev = accounts;
    setAccounts(next);
    setError(null);
    try {
      await putBudgetAccountOrder(token, actor, next.map((a) => a.id));
      await onSaved();
      await reloadAccounts();
    } catch (err) {
      setAccounts(prev);
      setError(err instanceof Error ? err.message : "Couldn't save account order.");
    }
  }

  async function handleAddAccount(e: React.FormEvent) {
    e.preventDefault();
    if (!actor || !newName.trim()) return;
    setBusy(true);
    setError(null);
    try {
      await postBudgetAccount(token, actor, {
        name: newName.trim(),
        accountType: newType,
        currency: newCurrency,
        color: newColor || undefined,
        creditLimit: newType === "credit" && newLimit.trim() ? Number(newLimit) : undefined,
      });
      setNewName("");
      setNewColor("");
      setNewLimit("");
      await onSaved();
      await reloadAccounts();
    } catch (err) {
      setError(err instanceof Error ? err.message : String(err));
    } finally {
      setBusy(false);
    }
  }

  async function handleTransfer(e: React.FormEvent) {
    e.preventDefault();
    if (!actor || !xferFrom || !xferTo || !xferAmount.trim()) return;
    if (xferFrom === xferTo) {
      setError("Choose two different accounts.");
      return;
    }
    setError(null);
    const body = {
      amountInput: xferAmount.trim(),
      toAmountInput: xferToAmount.trim() || undefined,
      fromAccountId: Number(xferFrom),
      toAccountId: Number(xferTo),
      note: xferNote.trim() || undefined,
      transactionDate: xferDate || undefined,
    };
    await transferSave.run(async () => {
      try {
        await postBudgetTransfer(token, actor, body, transferSave.key(body));
        transferSave.rotate();
        setXferAmount("");
        setXferToAmount("");
        setXferNote("");
        await onSaved();
        await reloadAccounts();
      } catch (err) {
        setError(err instanceof Error ? err.message : String(err));
      }
    });
  }

  async function handleArchive(id: number) {
    if (!actor || !window.confirm("Archive this account? It will be hidden from pickers but history remains."))
      return;
    setBusy(true);
    try {
      await patchBudgetAccount(token, actor, id, { isActive: false });
      await onSaved();
      await reloadAccounts();
    } catch (err) {
      setError(err instanceof Error ? err.message : String(err));
    } finally {
      setBusy(false);
    }
  }

  async function handleRestore(id: number) {
    if (!actor) return;
    setBusy(true);
    try {
      await patchBudgetAccount(token, actor, id, { isActive: true });
      await onSaved();
      await reloadAccounts();
    } catch (err) {
      setError(err instanceof Error ? err.message : String(err));
    } finally {
      setBusy(false);
    }
  }

  function startEdit(a: BudgetAccount) {
    setEditId(a.id);
    setEditName(a.name);
    setEditType(a.accountType);
    setEditCurrency(a.currency || "USD");
    setEditColor(a.color ?? "");
    setEditLimit(a.creditLimit != null ? String(a.creditLimit) : "");
  }

  async function handleSaveEdit(id: number) {
    if (!actor || !editName.trim()) return;
    setBusy(true);
    setError(null);
    try {
      await patchBudgetAccount(token, actor, id, {
        name: editName.trim(),
        accountType: editType,
        currency: editCurrency,
        color: editColor,
        creditLimit: editType === "credit" && editLimit.trim() ? Number(editLimit) : undefined,
      });
      setEditId(null);
      await onSaved();
      await reloadAccounts();
    } catch (err) {
      setError(err instanceof Error ? err.message : String(err));
    } finally {
      setBusy(false);
    }
  }

  async function handleColorChange(id: number, color: string) {
    if (!actor) return;
    setColorBusyId(id);
    setError(null);
    try {
      await patchBudgetAccount(token, actor, id, { color });
      await onSaved();
      await reloadAccounts();
    } catch (err) {
      setError(err instanceof Error ? err.message : String(err));
    } finally {
      setColorBusyId(null);
    }
  }

  return (
    <section className="hb-card p-4">
      <div className="mb-3 flex flex-wrap items-center justify-between gap-2">
        <h2 className="text-lg font-medium text-white">Accounts & transfers</h2>
        <label className="flex items-center gap-2 text-xs text-slate-400">
          <input
            type="checkbox"
            checked={showArchived}
            onChange={(e) => setShowArchived(e.target.checked)}
          />
          Show archived
        </label>
      </div>
      <p className="mb-3 text-xs text-slate-500">
        Track balances across checking, savings, cash, credit, or investments. Transfers move money between accounts
        without affecting category totals. Investment accounts are transfer-only: record their total value from the
        account page when it changes, and the difference shows as a gain or loss — never spend. Gift cards that cost
        less than they load (Costco $80 → DoorDash $100) use two amounts — the extra is a bonus on the destination
        balance, not income.
      </p>

      {showOpeningWizard && actor && (
        <div className="mb-4">
          <BudgetOpeningBalanceWizard token={token} actor={actor} accounts={accounts} onSaved={onSaved} />
        </div>
      )}

      {accounts.length === 0 ? (
        <p className="mb-3 text-sm text-slate-500">No accounts yet.</p>
      ) : (
        <>
          {canReorder && (
            <p className="mb-2 text-[11px] text-slate-500">Drag the dotted handle to reorder.</p>
          )}
          <AccountReorderList
            items={accounts}
            enabled={canReorder}
            listClassName="mb-4 space-y-2 text-sm"
            onReorder={(next) => void persistOrder(next)}
            renderItem={(a, handle) => (
            <div
              className={`flex items-start gap-1 rounded border px-2 py-2 ${
                a.isActive === false
                  ? "border-slate-800/60 text-slate-500"
                  : "border-slate-800 text-slate-300"
              }`}
            >
              {handle}
              <div className="min-w-0 flex-1">
              {editId === a.id ? (
                <div className="space-y-2">
                  <input
                    value={editName}
                    onChange={(e) => setEditName(e.target.value)}
                    className="w-full hb-input px-2 py-1 text-sm text-slate-100"
                  />
                  <div className="grid gap-2 sm:grid-cols-2">
                    <select
                      value={editType}
                      onChange={(e) => setEditType(e.target.value)}
                      className="hb-input px-2 py-1 text-sm text-slate-100"
                    >
                      <option value="checking">Checking</option>
                      <option value="savings">Savings</option>
                      <option value="credit">Credit</option>
                      <option value="cash">Cash</option>
                      <option value="investment">Investment</option>
                    </select>
                    <select
                      value={editCurrency}
                      onChange={(e) => setEditCurrency(e.target.value)}
                      className="hb-input px-2 py-1 text-sm text-slate-100"
                    >
                      {["USD", "EUR", "GBP", "CAD", "AUD", "JPY"].map((c) => (
                        <option key={c} value={c}>
                          {c}
                        </option>
                      ))}
                    </select>
                  </div>
                  {editType === "credit" && (
                    <input
                      value={editLimit}
                      onChange={(e) => setEditLimit(e.target.value)}
                      placeholder="Credit limit"
                      inputMode="decimal"
                      className="w-full hb-input px-2 py-1 text-sm text-slate-100"
                    />
                  )}
                  <ColorSwatchPicker value={editColor} onChange={setEditColor} />
                  <div className="flex gap-2">
                    <button type="button" className="text-xs text-blue-400" disabled={busy} onClick={() => void handleSaveEdit(a.id)}>
                      Save
                    </button>
                    <button type="button" className="text-xs text-slate-400" onClick={() => setEditId(null)}>
                      Cancel
                    </button>
                  </div>
                </div>
              ) : (
                <div className="space-y-2">
                <div className="flex flex-wrap items-center justify-between gap-2">
                  <span className="flex items-center gap-2">
                    {actor ? (
                      <button
                        type="button"
                        title="Change color"
                        aria-label={`Change color for ${a.name}`}
                        aria-expanded={colorEditId === a.id}
                        disabled={colorBusyId === a.id}
                        onClick={() => setColorEditId((id) => (id === a.id ? null : a.id))}
                        className="h-5 w-5 shrink-0 rounded-full border border-slate-600 hover:ring-2 hover:ring-white/70 disabled:opacity-50"
                        style={{ backgroundColor: a.color || "#64748b" }}
                      />
                    ) : (
                      <span
                        className="h-5 w-5 shrink-0 rounded-full border border-slate-700"
                        style={{ backgroundColor: a.color || "#64748b" }}
                      />
                    )}
                    {a.name}{" "}
                    <span className="text-xs text-slate-500">
                      ({accountTypeLabel(a.accountType)}
                      {a.currency !== "USD" ? ` · ${a.currency}` : ""})
                      {a.isActive === false ? " · archived" : ""}
                    </span>
                  </span>
                  <span className="flex items-center gap-2">
                    <span className="font-medium text-white">${formatMoney(a.currentBalance)}</span>
                    {actor && (
                      <button type="button" className="text-xs text-blue-400" disabled={busy} onClick={() => startEdit(a)}>
                        Edit
                      </button>
                    )}
                    {actor && a.isActive !== false && (
                      <button
                        type="button"
                        className="text-xs text-slate-400 hover:text-slate-200"
                        disabled={busy}
                        onClick={() => void handleArchive(a.id)}
                      >
                        Archive
                      </button>
                    )}
                    {actor && a.isActive === false && (
                      <button
                        type="button"
                        className="text-xs text-blue-400"
                        disabled={busy}
                        onClick={() => void handleRestore(a.id)}
                      >
                        Restore
                      </button>
                    )}
                  </span>
                </div>
                {colorEditId === a.id && actor && (
                  <ColorSwatchPicker
                    value={a.color ?? ""}
                    onChange={(color) => void handleColorChange(a.id, color)}
                    label={colorBusyId === a.id ? "Saving color…" : "Account color"}
                  />
                )}
                </div>
              )}
              </div>
            </div>
            )}
          />
        </>
      )}

      {error && <p className="mb-3 text-sm text-red-300">{error}</p>}

      {actor && (
        <div className="grid gap-6 lg:grid-cols-2">
          <form onSubmit={(e) => void handleAddAccount(e)} className="space-y-2 border-t border-slate-800 pt-3">
            <p className="text-xs font-medium text-slate-400">Add account</p>
            <input
              value={newName}
              onChange={(e) => setNewName(e.target.value)}
              placeholder="Name"
              required
              className="w-full hb-input px-2 py-1 text-sm text-slate-100"
            />
            <select
              value={newType}
              onChange={(e) => setNewType(e.target.value)}
              className="w-full hb-input px-2 py-1 text-sm text-slate-100"
            >
              <option value="checking">Checking</option>
              <option value="savings">Savings</option>
              <option value="credit">Credit</option>
              <option value="cash">Cash</option>
              <option value="investment">Investment</option>
            </select>
            <select
              value={newCurrency}
              onChange={(e) => setNewCurrency(e.target.value)}
              className="w-full hb-input px-2 py-1 text-sm text-slate-100"
            >
              {["USD", "EUR", "GBP", "CAD", "AUD", "JPY"].map((c) => (
                <option key={c} value={c}>
                  {c}
                </option>
              ))}
            </select>
            {newType === "credit" && (
              <input
                value={newLimit}
                onChange={(e) => setNewLimit(e.target.value)}
                placeholder="Credit limit (optional)"
                inputMode="decimal"
                className="w-full hb-input px-2 py-1 text-sm text-slate-100"
              />
            )}
            <ColorSwatchPicker value={newColor} onChange={setNewColor} />
            <button
              type="submit"
              disabled={busy}
              className="rounded bg-slate-700 px-3 py-1 text-xs text-white disabled:opacity-50"
            >
              Add account
            </button>
          </form>

          <form onSubmit={(e) => void handleTransfer(e)} className="space-y-2 border-t border-slate-800 pt-3">
            <p className="text-xs font-medium text-slate-400">Transfer between accounts</p>
            <AccountSelect
              accounts={activeAccounts}
              value={xferFrom}
              onChange={setXferFrom}
              placeholder="From"
              required
            />
            <AccountSelect
              accounts={activeAccounts}
              value={xferTo}
              onChange={setXferTo}
              placeholder="To"
              required
            />
            <TransferAmountFields
              paid={xferAmount}
              received={xferToAmount}
              onPaidChange={setXferAmount}
              onReceivedChange={setXferToAmount}
            />
            <label className="block text-xs text-slate-400">
              Date
              <input
                type="date"
                required
                value={xferDate}
                onChange={(e) => setXferDate(e.target.value)}
                className="mt-1 w-full hb-input px-2 py-1 text-sm text-slate-100"
              />
            </label>
            <input
              value={xferNote}
              onChange={(e) => setXferNote(e.target.value)}
              placeholder="Note (optional)"
              className="w-full hb-input px-2 py-1 text-sm text-slate-100"
            />
            <button
              type="submit"
              disabled={busy || transferSave.busy || activeAccounts.length < 2}
              className="rounded bg-gradient-to-r from-blue-600 to-blue-700 px-3 py-1 text-xs text-white disabled:opacity-50"
            >
              Record transfer
            </button>
          </form>
        </div>
      )}
    </section>
  );
}
