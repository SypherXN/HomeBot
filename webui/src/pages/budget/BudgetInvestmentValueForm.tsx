import { useState } from "react";
import { postBudgetAccountValue, type BudgetAccount } from "../../api";
import { todayBudgetDate } from "../../lib/budgetTransactionDate";
import { formatMoney, formatSignedMoney } from "../../lib/budgetMoney";
import { useSubmitLock } from "../../lib/useSubmitLock";

type Props = {
  token: string;
  actor: string;
  account: BudgetAccount;
  /** Called with the valuation's date so the page can show that month's ledger. */
  onSaved: (asOfDate: string) => Promise<void>;
};

function today(): string {
  return todayBudgetDate();
}

/** Pull the server's `detail` out of apiJson's "<status>: <json body>" error. */
function readApiError(err: unknown): { message: string; code: string | null } {
  const raw = err instanceof Error ? err.message : String(err);
  const brace = raw.indexOf("{");
  if (brace >= 0) {
    try {
      const body = JSON.parse(raw.slice(brace)) as {
        detail?: unknown;
        message?: unknown;
        code?: unknown;
      };
      const detail =
        typeof body.detail === "string"
          ? body.detail
          : typeof body.message === "string"
            ? body.message
            : null;
      return { message: detail ?? raw, code: typeof body.code === "string" ? body.code : null };
    } catch {
      // Not JSON; show the original message.
    }
  }
  return { message: raw, code: null };
}

/** Record an investment account's total value now and then; never spend or income. */
export default function BudgetInvestmentValueForm({ token, actor, account, onSaved }: Props) {
  const [open, setOpen] = useState(false);
  const [value, setValue] = useState("");
  const [date, setDate] = useState(today);
  const [error, setError] = useState<string | null>(null);
  const [success, setSuccess] = useState<string | null>(null);
  const save = useSubmitLock();

  if (!open) {
    return (
      <div className="flex flex-wrap items-center justify-between gap-2 rounded-lg border border-slate-800 bg-slate-950/40 px-3 py-2">
        <p className="text-xs text-slate-500">Value updates are recorded by hand and never count as spend.</p>
        <button
          type="button"
          aria-expanded={false}
          onClick={() => {
            // One idempotency key per form open; retries reuse it, reopening starts fresh.
            save.rotate();
            setSuccess(null);
            setError(null);
            setOpen(true);
          }}
          className="rounded-lg hb-btn-soft px-3 py-1.5 text-sm text-slate-200"
        >
          Update value
        </button>
      </div>
    );
  }

  async function handleSubmit(e: React.FormEvent) {
    e.preventDefault();
    if (!actor || !value.trim()) return;
    await save.run(async () => {
      setError(null);
      setSuccess(null);
      try {
        const result = await postBudgetAccountValue(
          token,
          actor,
          account.id,
          {
            amountInput: value.trim(),
            asOfDate: date || undefined,
          },
          save.key()
        );
        setValue("");
        setSuccess(
          `Value updated to $${formatMoney(result.balance)} (${formatSignedMoney(result.delta)} since last update).`
        );
        // The next distinct update needs a new key; a failed retry keeps this one.
        save.rotate();
        await onSaved(result.asOfDate || date);
      } catch (err) {
        const info = readApiError(err);
        if (info.code === "transaction_conflict") {
          setError(
            "That value update was already undone. Nothing was changed — enter the new total to record a fresh update."
          );
          // The original row is gone, so replaying this key would conflict forever.
          save.rotate();
        } else {
          setError(info.message);
        }
      }
    });
  }

  return (
    <form
      onSubmit={(e) => void handleSubmit(e)}
      className="space-y-3 rounded-lg border border-slate-700/80 bg-slate-950/40 p-3"
      aria-label="Update investment value"
    >
      <div className="flex items-start justify-between gap-2">
        <div>
          <p className="text-sm font-medium text-slate-200">Update value</p>
          <p className="mt-0.5 text-xs text-slate-500">
            Enter the account&apos;s total value. The change since the last update is a gain or loss — not spend or
            income.
          </p>
        </div>
        <button
          type="button"
          aria-expanded
          disabled={save.busy}
          onClick={() => {
            setOpen(false);
            setError(null);
          }}
          className="shrink-0 text-xs text-slate-400 hover:text-slate-200 disabled:opacity-50"
        >
          Cancel
        </button>
      </div>
      <div className="grid gap-3 sm:grid-cols-2">
        <label className="block text-xs text-slate-400">
          New total
          <input
            required
            inputMode="decimal"
            value={value}
            onChange={(e) => setValue(e.target.value)}
            placeholder={`Current $${formatMoney(account.currentBalance)}`}
            className="mt-1 w-full hb-input px-2 py-1.5 text-sm text-slate-100"
          />
        </label>
        <label className="block text-xs text-slate-400">
          As of
          <input
            type="date"
            max={today()}
            value={date}
            onChange={(e) => setDate(e.target.value)}
            className="mt-1 w-full hb-input px-2 py-1.5 text-sm text-slate-100"
          />
        </label>
      </div>
      {error && <p className="text-xs text-red-300">{error}</p>}
      {success && <p className="text-xs text-emerald-300">{success}</p>}
      <button
        type="submit"
        disabled={save.busy || !value.trim()}
        className="rounded-lg bg-gradient-to-r from-blue-600 to-blue-700 px-3 py-1.5 text-sm font-medium text-white disabled:opacity-50"
      >
        {save.busy ? "Saving…" : "Update value"}
      </button>
    </form>
  );
}
