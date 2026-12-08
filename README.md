# Paymos Payment Plugin for nopCommerce 4.80

Official Paymos crypto payment plugin (`Payments.Paymos`) for **nopCommerce 4.80**.

Accept **USDT, USDC, USD1, DAI** stablecoins and gold-backed **XAUT** across **13 mainnet networks** through Paymos hosted checkout, with unified per-asset merchant balances, HMAC-SHA256 signed API calls, raw-byte webhook verification, and full server-calculated invoice refunds.

- **Website:** https://paymos.io
- **Documentation:** https://paymos.io/docs
- **Webhooks Guide:** https://paymos.io/docs/webhooks
- **Source Repository:** https://github.com/Paymos-labs/nopcommerce-paymos
- **Support:** support@paymos.io

## Supported Assets, Networks & Pricing

Paymos is a **custodial** crypto payment processor with unified merchant balances per asset (double-entry ledger, no rolling reserves, and no settlement holding periods).

- **5 accepted assets:** 4 stablecoins (`USDT`, `USDC`, `USD1`, `DAI`) and 1 gold-backed asset (`XAUT`).
- **13 mainnet deposit networks:** `TRC20`, `ERC20`, `BEP20`, `POLYGON`, `ARBITRUM`, `OPTIMISM`, `BASE`, `TON`, `AVAX`, `SOL`, `NEAR`, `PLASMA`, `SUI`.
- **11 mainnet withdrawal networks:** `TRC20`, `ERC20`, `BEP20`, `POLYGON`, `ARBITRUM`, `OPTIMISM`, `BASE`, `TON`, `AVAX`, `SOL`, `PLASMA` (`NEAR` and `SUI` are deposit-only).
- **45 fiat pricing currencies:** Invoice amounts are priced in your nopCommerce store currency (USD, EUR, GBP, and 42 additional ISO-4217 currencies) or directly in supported crypto assets; the rate locks when the customer confirms payment on checkout.
- **Pricing:** Standard **1.0%** incoming processing fee (`0.3%` on request for high-volume merchants), with **0% Paymos withdrawal commission** (only the route's disclosed network fee applies).

## Architecture

The repository is structured into two layers:

1. **`src/Paymos.Nop.Core/` (`net8.0`)** — Standalone class library containing all Paymos protocol, cryptography, webhook verification, anti-SSRF URL validation, HTTP client, and order state transition logic with zero external NuGet dependencies. Compiles and tests completely standalone via `dotnet test`.
2. **`src/Nop.Plugin.Payments.Paymos/` (`net9.0`, nopCommerce 4.80)** — Native nopCommerce 4.80 `IPaymentMethod` redirection plugin (`Nop.Plugin.Payments.Paymos.dll` + `Paymos.Nop.Core.dll`) implementing hosted checkout redirection, admin configuration with masked secret handling, anonymous signed webhook processing, and full order refunds via `POST /v1/refunds`.

## Installation

### Option 1: Upload via nopCommerce Admin (Recommended)

1. Download `paymos-nopcommerce-4.80.zip` from the nopCommerce Marketplace or GitHub Releases.
2. In your nopCommerce Admin panel, go to **Configuration → Local plugins**.
3. Click **Upload plugin or theme** and upload `paymos-nopcommerce-4.80.zip` (packaged with root `uploadedItems.json` and `4.80/Payments.Paymos/`).
4. Locate **Paymos Crypto Payments (USDT, USDC, USD1, DAI, XAUT)**, click **Install**, and restart the application when prompted.

### Option 2: Build From Source Against nopCommerce 4.80

1. Copy `src/Paymos.Nop.Core/` and `src/Nop.Plugin.Payments.Paymos/` into `src/Plugins/` of your nopCommerce 4.80 source tree.
2. Build in Release mode (or run `./scripts/package-marketplace.sh /path/to/nopCommerce` on Linux/macOS or `.\scripts\package-marketplace.ps1 -NopCommerceDir C:\path\to\nopCommerce` on Windows).

## Configuration

1. Sign in to the [Paymos Merchant Dashboard](https://paymos.io), create a project, and generate a **Payment API Key** (`pk_...`) and **API Secret**.
2. In nopCommerce Admin, open **Configuration → Payment methods → Paymos Crypto Payments → Configure**.
3. Enter your **Project ID**, **API Key**, **API Secret**, and **Webhook Secret** (`whsec_...`). Keep **API Base URL** set to `https://api.paymos.io` and **Webhook Timestamp Tolerance** at `300` seconds.
4. Copy the displayed **Webhook Endpoint URL** (`https://your-store.example/Plugins/Paymos/Webhook`) into your Paymos Dashboard webhook configuration.
5. Click **Save**, then activate **Paymos Crypto Payments** under **Configuration → Payment methods**.

Existing saved API and webhook secrets are never rendered back in HTML inputs and are preserved automatically if you submit the settings form with blank secret fields.

## Security & Protocol Guarantees

- **Canonical HMAC-SHA256 Signing:** Signs `{timestamp}\n{METHOD}\n{path}\n{query}\n{body_hash}` with `X-Request-Timestamp` and `Authorization: HMAC-SHA256 {api_key}:{base64}` (using an empty body hash `""` for body-less requests and RFC 3986 query canonicalization).
- **Strict Webhook Verification:** Accepts only `X-Webhook-Signature: t={unix},v1={hex}` verified over exact raw request bytes before any UTF-8/JSON decoding, with dual-`v1` secret rotation, constant-time comparison (`CryptographicOperations.FixedTimeEquals`), strict positive timestamp parsing, strict 64-character lowercase hex `v1` validation, bounded body reads (1 MiB), and JSON object root enforcement.
- **Anti-SSRF & Open-Redirect Defense:** Enforces HTTPS-only base URLs rejecting userinfo, query/fragment injection, CRLF/NUL bytes, IPv4/IPv6/hex/octal/integer IPs, loopback/private/link-local/metadata hosts, and invalid punycode TLDs. Customer redirection validates `payment_url` against trusted Paymos HTTPS checkout hosts only.
- **Hardened HTTP Client:** Disables automatic redirects (`AllowAutoRedirect = false`) to prevent `Authorization` header leakage, requires TLS 1.2+, caps response reads at 10 MiB, and applies safe idempotent retries (`GET` on 5xx/transport errors; `GET`/`POST` on 429 with bounded `Retry-After`).
- **Idempotent Order Transitions:** Verifies `invoice_id`, `external_order_id`, order amount, and currency consistency before marking orders paid, never double-marks paid orders, and never regresses paid or refunded orders on stale events.

## Running Unit & Conformance Tests

```bash
dotnet test Paymos.Nop.sln --configuration Release
```

The test suite verifies all canonical signing vectors, all 16 signed TON webhook fixtures, webhook header/timestamp/raw-byte security, anti-SSRF and open-redirect filters, HTTP retry/redirect/size-limit rules, and idempotent nopCommerce order state transitions.

## License

MIT License — see [LICENSE](LICENSE).
