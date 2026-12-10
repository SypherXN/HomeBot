import { cleanup, render, screen, waitFor } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import BudgetAnnualSnapshot from "./BudgetAnnualSnapshot";
import * as api from "../../api";

vi.mock("../../api", () => ({
  getBudgetTaxSummary: vi.fn(),
  getBudgetGoals: vi.fn(),
  getBudgetTrends: vi.fn(),
  getBudgetSummaryMonth: vi.fn(),
}));

describe("BudgetAnnualSnapshot", () => {
  beforeEach(() => {
    vi.clearAllMocks();
    vi.mocked(api.getBudgetTaxSummary).mockResolvedValue([]);
    vi.mocked(api.getBudgetGoals).mockResolvedValue([]);
  });

  afterEach(() => {
    cleanup();
  });

  it("sums all 12 months for a historical year and formats negative net with −$", async () => {
    const pastYear = new Date().getFullYear() - 1;
    vi.mocked(api.getBudgetTrends).mockResolvedValue([
      { month: `${pastYear}-03`, total: 200 } as api.BudgetTrendPoint,
    ]);
    vi.mocked(api.getBudgetSummaryMonth).mockImplementation(async (_token, month) => {
      const m = Number(month.split("-")[1]);
      return {
        month,
        totalIncome: m === 1 ? 100 : 0,
        totalExpenses: m === 12 ? 250.5 : 0,
      } as Awaited<ReturnType<typeof api.getBudgetSummaryMonth>>;
    });

    render(<BudgetAnnualSnapshot token="tok" year={pastYear} />);

    await waitFor(() => expect(screen.getByText("Year totals income")).toBeInTheDocument());
    expect(screen.getByText(/Year totals, tax-tagged spending/)).toBeInTheDocument();
    expect(screen.getByText("$100.00")).toBeInTheDocument();
    expect(screen.getByText("$250.50")).toBeInTheDocument();
    expect(screen.getByText("−$150.50")).toBeInTheDocument();
  });

  it("clamps trend request to 36 months and shows unavailable note for older years", async () => {
    const oldYear = new Date().getFullYear() - 5;
    vi.mocked(api.getBudgetTrends).mockResolvedValue([
      { month: `${new Date().getFullYear()}-01`, total: 50 } as api.BudgetTrendPoint,
    ]);
    vi.mocked(api.getBudgetSummaryMonth).mockResolvedValue({
      month: `${oldYear}-01`,
      totalIncome: 0,
      totalExpenses: 0,
    } as Awaited<ReturnType<typeof api.getBudgetSummaryMonth>>);

    render(<BudgetAnnualSnapshot token="tok" year={oldYear} />);

    await waitFor(() =>
      expect(screen.getByText("Monthly trend is only available for the last 36 months.")).toBeInTheDocument()
    );
    expect(api.getBudgetTrends).toHaveBeenCalledWith("tok", 36, "category");
    expect(screen.queryByRole("listitem")).not.toBeInTheDocument();
  });

  it("shows Year-to-date labels for the current year", async () => {
    const currentYear = new Date().getFullYear();
    vi.mocked(api.getBudgetTrends).mockResolvedValue([]);
    vi.mocked(api.getBudgetSummaryMonth).mockResolvedValue({
      month: `${currentYear}-01`,
      totalIncome: 10,
      totalExpenses: 10,
    } as Awaited<ReturnType<typeof api.getBudgetSummaryMonth>>);

    render(<BudgetAnnualSnapshot token="tok" year={currentYear} />);

    await waitFor(() => expect(screen.getByText("YTD income")).toBeInTheDocument());
    expect(screen.getByText(/Year-to-date totals, tax-tagged spending/)).toBeInTheDocument();
    expect(screen.getByText("+$0.00")).toBeInTheDocument();
  });

  it("surfaces the partial-failure warning and keeps the months that loaded", async () => {
    const pastYear = new Date().getFullYear() - 1;
    const failedMonth = `${pastYear}-05`;
    vi.mocked(api.getBudgetTrends).mockResolvedValue([]);
    vi.mocked(api.getBudgetSummaryMonth).mockImplementation(async (_token, month) => {
      if (month === failedMonth) throw new Error("month failed");
      return {
        month,
        totalIncome: 10,
        totalExpenses: 1,
      } as Awaited<ReturnType<typeof api.getBudgetSummaryMonth>>;
    });

    render(<BudgetAnnualSnapshot token="tok" year={pastYear} />);

    await waitFor(() => expect(screen.getByText(/Some monthly summaries failed to load/)).toBeInTheDocument());
    expect(screen.getByText(/totals may be incomplete/)).toBeInTheDocument();
    expect(screen.getByText(new RegExp(`\\(${failedMonth}\\)`))).toBeInTheDocument();
    // 11 months loaded (one failed) so the totals still render.
    expect(screen.getByText("$110.00")).toBeInTheDocument();
    expect(screen.getByText("$11.00")).toBeInTheDocument();
    // A partial failure is a warning, not the full-page error.
    expect(screen.queryByText(/month failed/)).toBeNull();
  });
});
