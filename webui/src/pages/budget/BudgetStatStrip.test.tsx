import { cleanup, render, screen } from "@testing-library/react";
import { afterEach, describe, expect, it } from "vitest";
import BudgetStatStrip from "./BudgetStatStrip";

function renderStrip(investedThisMonth: number, investmentBalance: number) {
  render(
    <BudgetStatStrip
      leftToBudget={0}
      billsDueCount={0}
      alertCount={0}
      daysLeft={3}
      spentPct={0}
      investedThisMonth={investedThisMonth}
      investmentBalance={investmentBalance}
    />
  );
}

describe("BudgetStatStrip investments", () => {
  afterEach(() => cleanup());

  it("does not mark a zero investment contribution as good", () => {
    renderStrip(0, 0);
    const value = screen.getByText("+$0.00");
    expect(value.className).toContain("text-white");
    expect(value.className).not.toContain("text-emerald-400");
  });

  it("uses a minus sign for a negative investment balance", () => {
    renderStrip(0, -123.45);
    expect(screen.getByText("−$123.45")).toBeInTheDocument();
  });
});
