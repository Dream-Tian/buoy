# Third-party notices

The files in `Pricing/` and `QuotaEstimate/` adapt portions of
[Agent Speed](https://github.com/zoefix/agent-speed) (MIT):

- `Pricing/prices.json` — the Agent Speed `spec/assets/prices-schema-2.json` price table (schema 2, version 15, updated
  2026-12-11), with local KoiDial supplements on 2026-12-17 (version 16: eight new models and the DeepSeek V4.1 Flash
  1214 alias), 2026-12-21 (version 17: `codex-auto-review` short/long context prices), and 2026-12-24 (version 18:
  `kimi-k3.2-flash` prices). The source CSV and change notes are in `docs/pricing/`,
  `docs/pricing-2026-12-17-update.md`, `docs/pricing-2026-12-21-update.md`, and `docs/pricing-2026-12-24-update.md`.
- `Pricing/ModelResolver.cs`, `Pricing/UtcDay.cs`, and the price model/record definitions in
  `Pricing/PriceModels.cs` — ported from its pricing module (namespace changed; diagnostics/reporting dependencies removed).
- `QuotaEstimate/CapVote.cs`, `QuotaEstimate/EstimateMath.cs`, `QuotaEstimate/EstimateLimits.cs` — ported/trimmed
  from its quota-estimate module; `QuotaEstimate/QuotaEstimator.cs` is KoiDial's smaller single-machine implementation
  of the ideas in `QUOTAS.md` §10.

```
MIT License

Copyright (c) 2026 zoefix

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
```
