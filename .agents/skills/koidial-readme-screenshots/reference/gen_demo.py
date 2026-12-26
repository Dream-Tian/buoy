#!/usr/bin/env python3
"""Generate plausible sample usage-history rows for the README screenshots.

All values are invented. Dates are anchored to "today" so the seven-day view
looks current whenever the screenshots are regenerated.
"""
from __future__ import annotations

import json
import sys
from datetime import date, timedelta
from pathlib import Path

OUT = Path(sys.argv[1]) if len(sys.argv) > 1 else Path(__file__).with_name("demo-usage.json")
TODAY = date.today()

CURRENT_DAYS = [TODAY - timedelta(days=6 - i) for i in range(7)]
PREV_DAYS = [TODAY - timedelta(days=13 - i) for i in range(7)]

# -- current 7-day totals, invented but internally consistent -----------------

# day -> requests / input / output
DAY_REQUESTS = [700, 850, 520, 650, 1908, 955, 1246]  # 6829
DAY_INPUT = [8_000_000, 9_500_000, 6_800_000, 8_500_000, 14_500_000, 7_000_700, 12_128_800]  # 66,429,500
DAY_OUTPUT = [480_000, 590_000, 410_000, 500_000, 880_000, 342_800, 711_200]  # 3,914,000
DAY_COST = [8_110_000, 12_120_000, 7_930_000, 10_640_000, 20_530_000, 9_050_000, 25_280_000]  # 93,660,000
# explicit daily average speeds (tok/s) so the overlay line has a realistic shape
DAY_SPEED = [54.0, 62.5, 51.0, 63.5, 68.0, 44.2, 56.7]

MODELS = [
    # source, model, requests, input, cached, output, cost_usd, target speed
    ("codex", "gpt-5.2", 3120, 30_000_000, 27_500_000, 1_830_000, 45.10, 64.0),
    ("codex", "gpt-5.3-codex", 1000, 10_000_000, 9_000_000, 650_000, 13.50, 60.0),
    ("claude", "claude-sonnet-4-5", 1180, 12_000_000, 10_200_000, 660_000, 21.40, 55.0),
    ("dsh", "deepseek-v3", 900, 9_000_000, 8_000_000, 480_000, 8.30, 50.0),
    ("dsh", "deepseek-v4.1-flash-1214", 629, 5_429_500, 4_500_000, 294_000, 5.36, 45.0),
]


def allocate(total: int, weights: list[float]) -> list[int]:
    """Largest-remainder apportionment: integer parts that sum exactly to total."""
    if total == 0:
        return [0] * len(weights)
    scale = sum(weights)
    raw = [total * w / scale for w in weights]
    base = [int(x) for x in raw]
    remainder = total - sum(base)
    order = sorted(range(len(raw)), key=lambda i: (raw[i] - base[i], i), reverse=True)
    for i in order[:remainder]:
        base[i] += 1
    return base


def row(day: date, source: str, model: str, requests: int, input_tokens: int,
        cached: int, output: int, cost: int, measured_ms: int) -> dict:
    return {
        "day": day.isoformat(),
        "source": source,
        "model": model,
        "requests": requests,
        "input_tokens": input_tokens,
        "cached_input_tokens": cached,
        "cache_write_input_tokens": 0,
        "output_tokens": output,
        "reasoning_tokens": int(round(output * 0.18)),
        "measured_output_tokens": output,
        "measured_ms": measured_ms,
        "cost_micro_usd": cost,
        "unpriced_requests": 0,
    }


rows: list[dict] = []

# Allocate every model's totals over the seven days using the same daily
# weights, then use the actual row sums for the last digit.
for source, model, requests, input_tokens, cached, output, cost_usd, speed in MODELS:
    req_by_day = allocate(requests, DAY_REQUESTS)
    in_by_day = allocate(input_tokens, DAY_INPUT)
    cached_by_day = allocate(cached, DAY_INPUT)
    out_by_day = allocate(output, DAY_OUTPUT)
    cost_by_day = allocate(int(round(cost_usd * 1_000_000)), DAY_COST)
    ms_total = int(round(output * 1000 / speed))
    ms_weights = [o * 1000 / sp for o, sp in zip(DAY_OUTPUT, DAY_SPEED)]
    ms_by_day = allocate(ms_total, ms_weights)
    for i, day in enumerate(CURRENT_DAYS):
        rows.append(row(day, source, model, req_by_day[i], in_by_day[i], cached_by_day[i],
                        out_by_day[i], cost_by_day[i], ms_by_day[i]))

# Large-remainder rounding can leave per-day sums one or two units off the
# intended daily totals. Put the difference back on the biggest model of
# that day so every daily rollup (and the 7-day summary) matches exactly.
current_rows_by_day = {d.isoformat(): [] for d in CURRENT_DAYS}
for r in rows:
    if r["day"] in current_rows_by_day:
        current_rows_by_day[r["day"]].append(r)

def close_gap(day_rows: list[dict], field: str, target: int) -> None:
    diff = target - sum(r[field] for r in day_rows)
    if diff:
        day_rows[0][field] += diff
        if field == "output_tokens":
            day_rows[0]["measured_output_tokens"] = day_rows[0]["output_tokens"]

for i, day in enumerate(CURRENT_DAYS):
    dr = sorted(current_rows_by_day[day.isoformat()], key=lambda r: r["requests"], reverse=True)
    close_gap(dr, "requests", DAY_REQUESTS[i])
    close_gap(dr, "input_tokens", DAY_INPUT[i])
    close_gap(dr, "output_tokens", DAY_OUTPUT[i])
    close_gap(dr, "cost_micro_usd", DAY_COST[i])
    # target the speed directly; nearest 1 ms is plenty for the displayed 2 decimals
    ms_target = int(round(DAY_OUTPUT[i] * 1000 / DAY_SPEED[i]))
    close_gap(dr, "measured_ms", ms_target)
    close_gap(dr, "cached_input_tokens", sum(r["cached_input_tokens"] for r in dr))

# Previous period: same models at roughly 60 % of the volume. It only feeds
# the "比前一段" summary text. Total measured ms is chosen for ~65.4 tok/s
# so the average-speed card reads a plausible negative delta.
prev_output = 2_372_000
prev_ms = int(round(prev_output * 1000 / 65.37))
prev_factor = prev_output / 3_914_000
prev_ms_by_model = []
for m in MODELS:
    prev_ms_by_model.append(max(1, int(round(m[3] * prev_factor))))
# Scale the per-model measured totals so the overall average is prev_ms.
sum_ms = sum(prev_ms_by_model)
prev_ms_by_model = [max(1, int(round(x * prev_ms / sum_ms))) for x in prev_ms_by_model]

for idx, (source, model, requests, input_tokens, cached, output, cost_usd, _speed) in enumerate(MODELS):
    f = prev_factor
    m_req = int(round(requests * f))
    m_in = int(round(input_tokens * f))
    m_cached = int(round(cached * f))
    m_out = int(round(output * f))
    m_cost = int(round(cost_usd * 1_000_000 * f))
    ms = prev_ms_by_model[idx]
    for i, day in enumerate(PREV_DAYS):
        w = DAY_OUTPUT[i] / sum(DAY_OUTPUT)
        rows.append(row(day, source, model, max(1, int(round(m_req * w))),
                        max(1, int(round(m_in * w))), max(0, int(round(m_cached * w))),
                        max(1, int(round(m_out * w))), int(round(m_cost * w)),
                        max(1, int(round(ms * w)))))

snapshot = {
    "schema_version": 1,
    "updated_at_ms": 0,
    "retention_days": 0,
    "rows": rows,
    "files": [],
}
OUT.write_text(json.dumps(snapshot, ensure_ascii=False, separators=(",", ":")), encoding="utf-8")

# Print the current-range totals for a quick sanity check.
cur = [r for r in rows if r["day"] in {d.isoformat() for d in CURRENT_DAYS}]
prev = [r for r in rows if r["day"] in {d.isoformat() for d in PREV_DAYS}]
for label, rs in [("current", cur), ("previous", prev)]:
    o = sum(r["output_tokens"] for r in rs)
    i = sum(r["input_tokens"] for r in rs)
    q = sum(r["requests"] for r in rs)
    c = sum(r["cost_micro_usd"] for r in rs)
    ms = sum(r["measured_ms"] for r in rs)
    print(f"{label}: requests={q} input={i} output={o} cost=${c / 1e6:.2f} avg={o * 1000 / ms:.2f} tok/s")
print("rows:", len(rows), "days:", [d.isoformat() for d in CURRENT_DAYS])
print("top input day:", max(CURRENT_DAYS, key=lambda d: sum(r['input_tokens'] for r in cur if r['day'] == d.isoformat())))
