import { describe, expect, it } from "vitest";
import {
  allocatePercents,
  formatMoney,
  formatSignedMoney,
  isIncomeLikeType,
  roundMoney,
  sumMoney,
  toCents,
} from "./budgetMoney";

describe("isIncomeLikeType", () => {
  it("treats reimbursements like income", () => {
    expect(isIncomeLikeType("income")).toBe(true);
    expect(isIncomeLikeType("reimbursement")).toBe(true);
    expect(isIncomeLikeType("expense")).toBe(false);
  });
});

describe("toCents / roundMoney", () => {
  it("rounds half away from zero, matching the server", () => {
    expect(toCents(1.005)).toBe(101);
    expect(toCents(-1.005)).toBe(-101);
    expect(toCents(2.675)).toBe(268);
    expect(toCents(0.125)).toBe(13);
    expect(toCents(-0.125)).toBe(-13);
    expect(toCents(0.004)).toBe(0);
    expect(roundMoney(19.994)).toBe(19.99);
  });

  it("never returns negative zero or a non-finite value", () => {
    expect(Object.is(toCents(-0.0001), 0)).toBe(true);
    expect(Object.is(roundMoney(-1e-12), 0)).toBe(true);
    expect(toCents(Number.NaN)).toBe(0);
    expect(toCents(Number.POSITIVE_INFINITY)).toBe(0);
  });
});

describe("sumMoney", () => {
  it("cancels float noise", () => {
    expect(0.1 + 0.2 - 0.3).not.toBe(0);
    expect(sumMoney([0.1, 0.2, -0.3])).toBe(0);
    expect(sumMoney(Array.from({ length: 10 }, () => 0.1))).toBe(1);
    expect(sumMoney([])).toBe(0);
  });

  it("accepts any iterable", () => {
    expect(sumMoney(new Map([["a", 0.1], ["b", 0.2]]).values())).toBe(0.3);
  });
});

describe("formatting", () => {
  it("never shows a negative zero", () => {
    expect(formatMoney(-0.004)).toBe(formatMoney(0));
    expect(formatMoney(-0.004)).not.toContain("-");
    expect(formatSignedMoney(-1e-9)).toBe("+$0.00");
    expect(formatSignedMoney(0.1 + 0.2 - 0.3)).toBe("+$0.00");
  });

  it("rounds half away from zero for display", () => {
    expect(formatMoney(1.005)).toBe(formatMoney(1.01));
    expect(formatSignedMoney(-2.675)).toBe(`−$${formatMoney(2.68)}`);
  });
});

describe("allocatePercents", () => {
  it("totals exactly 100 and is deterministic", () => {
    expect(allocatePercents([10, 10, 10])).toEqual([33.4, 33.3, 33.3]);
    expect(allocatePercents([10, 10, 10], 0)).toEqual([34, 33, 33]);
    expect(allocatePercents([1, 1, 1, 1, 1, 1, 1], 0).reduce((a, b) => a + b, 0)).toBe(100);
  });

  it("totals 100 for random cent amounts", () => {
    let seed = 7;
    const next = () => {
      seed = (seed * 1103515245 + 12345) % 2147483648;
      return seed;
    };
    for (let run = 0; run < 200; run++) {
      const totals = Array.from({ length: 1 + (next() % 11) }, () => (1 + (next() % 99999)) / 100);
      const tenths = allocatePercents(totals).map((p) => Math.round(p * 10));
      expect(tenths.reduce((a, b) => a + b, 0)).toBe(1000);
      const whole = allocatePercents(totals, 0);
      expect(whole.reduce((a, b) => a + b, 0)).toBe(100);
    }
  });

  it("handles empty, zero and single inputs", () => {
    expect(allocatePercents([])).toEqual([]);
    expect(allocatePercents([0, 0])).toEqual([0, 0]);
    expect(allocatePercents([42.42])).toEqual([100]);
    expect(allocatePercents([5, 0])).toEqual([100, 0]);
  });
});
