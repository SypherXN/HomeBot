import { cleanup, fireEvent, render, screen, waitFor } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import type { BudgetAccount } from "../../api";
import { jsonResponse } from "../../test/fetchMock";
import BudgetInvestmentValueForm from "./BudgetInvestmentValueForm";

const account: BudgetAccount = {
  id: 7,
  name: "Brokerage",
  accountType: "investment",
  currency: "USD",
  creditLimit: null,
  currentBalance: 12400,
  isActive: true,
};

function renderForm(onSaved = vi.fn(async () => {})) {
  render(
    <BudgetInvestmentValueForm token="tok" actor="42" account={account} onSaved={onSaved} />
  );
  return onSaved;
}

function headerOf(call: unknown): string | undefined {
  const init = (call as [string, RequestInit])[1];
  return (init.headers as Record<string, string> | undefined)?.["Idempotency-Key"];
}

describe("BudgetInvestmentValueForm", () => {
  beforeEach(() => {
    vi.stubEnv("VITE_API_BASE_URL", "http://localhost:5050");
  });

  afterEach(() => {
    cleanup();
    vi.unstubAllGlobals();
    vi.unstubAllEnvs();
  });

  it("posts the new total and date, then shows the signed change", async () => {
    const fetchMock = vi.fn(async () =>
      jsonResponse({ id: 99, accountId: 7, delta: 100, balance: 12500, asOfDate: "2026-01-15" }, 201)
    );
    vi.stubGlobal("fetch", fetchMock);
    const onSaved = renderForm();

    fireEvent.click(screen.getByRole("button", { name: "Update value" }));
    fireEvent.change(screen.getByLabelText("New total"), { target: { value: "12500" } });
    fireEvent.change(screen.getByLabelText("As of"), { target: { value: "2026-01-15" } });
    fireEvent.click(screen.getByRole("button", { name: "Update value" }));

    await waitFor(() => expect(fetchMock).toHaveBeenCalledTimes(1));
    const [url, init] = fetchMock.mock.calls[0] as unknown as [string, RequestInit];
    expect(url).toContain("/api/budget/accounts/7/value?actorUserId=42");
    expect(init.method).toBe("POST");
    expect(JSON.parse(String(init.body))).toEqual({
      amountInput: "12500",
      asOfDate: "2026-01-15",
    });
    expect(headerOf(fetchMock.mock.calls[0])).toMatch(/^[0-9a-f-]{30,}$/i);
    expect(await screen.findByText(/Value updated to \$12,500\.00 \(\+\$100\.00/)).toBeInTheDocument();
    expect(onSaved).toHaveBeenCalledWith("2026-01-15");
  });

  it("surfaces the server's date message as-is", async () => {
    const detail =
      "Value date can't be earlier than this account's latest activity (2026-01-15)";
    vi.stubGlobal(
      "fetch",
      vi.fn(async () => jsonResponse({ detail, code: "validation_error" }, 400))
    );
    renderForm();

    fireEvent.click(screen.getByRole("button", { name: "Update value" }));
    fireEvent.change(screen.getByLabelText("New total"), { target: { value: "12500" } });
    fireEvent.click(screen.getByRole("button", { name: "Update value" }));

    expect(await screen.findByText(detail)).toBeInTheDocument();
  });

  it("surfaces the archived-account message", async () => {
    vi.stubGlobal(
      "fetch",
      vi.fn(async () =>
        jsonResponse(
          { detail: "This account is archived. Restore it before updating its value.", code: "validation_error" },
          400
        )
      )
    );
    renderForm();

    fireEvent.click(screen.getByRole("button", { name: "Update value" }));
    fireEvent.change(screen.getByLabelText("New total"), { target: { value: "12500" } });
    fireEvent.click(screen.getByRole("button", { name: "Update value" }));

    expect(await screen.findByText(/Restore it before updating its value/)).toBeInTheDocument();
  });

  it("reuses the idempotency key when retrying after a network error", async () => {
    let attempts = 0;
    const fetchMock = vi.fn(async () => {
      attempts += 1;
      if (attempts === 1) throw new TypeError("Failed to fetch");
      return jsonResponse({ id: 99, accountId: 7, delta: 100, balance: 12500, asOfDate: "2026-01-15" }, 201);
    });
    vi.stubGlobal("fetch", fetchMock);
    renderForm();

    fireEvent.click(screen.getByRole("button", { name: "Update value" }));
    fireEvent.change(screen.getByLabelText("New total"), { target: { value: "12500" } });
    fireEvent.click(screen.getByRole("button", { name: "Update value" }));
    expect(await screen.findByText(/Failed to fetch/)).toBeInTheDocument();

    fireEvent.click(screen.getByRole("button", { name: "Update value" }));
    await waitFor(() => expect(fetchMock).toHaveBeenCalledTimes(2));

    expect(headerOf(fetchMock.mock.calls[0])).toBeTruthy();
    expect(headerOf(fetchMock.mock.calls[1])).toBe(headerOf(fetchMock.mock.calls[0]));
  });

  it("starts a new idempotency key when the form is reopened", async () => {
    const fetchMock = vi.fn(async () =>
      jsonResponse({ id: 99, accountId: 7, delta: 100, balance: 12500, asOfDate: "2026-01-15" }, 201)
    );
    vi.stubGlobal("fetch", fetchMock);
    renderForm();

    fireEvent.click(screen.getByRole("button", { name: "Update value" }));
    fireEvent.change(screen.getByLabelText("New total"), { target: { value: "12500" } });
    fireEvent.click(screen.getByRole("button", { name: "Update value" }));
    await waitFor(() => expect(fetchMock).toHaveBeenCalledTimes(1));

    fireEvent.click(screen.getByRole("button", { name: "Cancel" }));
    fireEvent.click(screen.getByRole("button", { name: "Update value" }));
    fireEvent.change(screen.getByLabelText("New total"), { target: { value: "13000" } });
    fireEvent.click(screen.getByRole("button", { name: "Update value" }));
    await waitFor(() => expect(fetchMock).toHaveBeenCalledTimes(2));

    expect(headerOf(fetchMock.mock.calls[0])).toBeTruthy();
    expect(headerOf(fetchMock.mock.calls[1])).not.toBe(headerOf(fetchMock.mock.calls[0]));
  });

  it("shows a plain message for a deleted-row idempotency conflict", async () => {
    vi.stubGlobal(
      "fetch",
      vi.fn(async () => jsonResponse({ code: "transaction_conflict", detail: "conflict" }, 409))
    );
    renderForm();

    fireEvent.click(screen.getByRole("button", { name: "Update value" }));
    fireEvent.change(screen.getByLabelText("New total"), { target: { value: "12500" } });
    fireEvent.click(screen.getByRole("button", { name: "Update value" }));

    expect(await screen.findByText(/That value update was already undone/)).toBeInTheDocument();
    expect(screen.queryByText(/transaction_conflict/)).not.toBeInTheDocument();
  });

  it("surfaces a validation error from the API", async () => {
    vi.stubGlobal(
      "fetch",
      vi.fn(async () => jsonResponse({ detail: "Value can't be negative.", code: "validation_error" }, 400))
    );
    renderForm();

    fireEvent.click(screen.getByRole("button", { name: "Update value" }));
    fireEvent.change(screen.getByLabelText("New total"), { target: { value: "-5" } });
    fireEvent.click(screen.getByRole("button", { name: "Update value" }));

    expect(await screen.findByText(/can't be negative/i)).toBeInTheDocument();
  });
});
