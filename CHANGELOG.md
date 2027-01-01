# Changelog

All notable changes to the Paymos Payment Plugin for nopCommerce are documented in this file.

## [Unreleased]

## [1.0.3] - 2027-01-01

- fix(plugins): enforce fail-closed auth, refund/lock guards, and invoice ownership across 23 plugins

## [1.0.2] - 2026-12-30

- fix(plugins,sdks): harden webhook env parity, retry storms, SSRF, redirects & release scripts (Waves 3-10)

### Fixed
- An order paid by the webhook while the customer was reopening the payment page is no longer marked as paid a second time.
- When Paymos does not respond in time, the customer now sees an error and can retry instead of staying on the page without a redirect.
- An interrupted webhook is now answered with `503`, so Paymos delivers it again. Before, it was acknowledged and lost.

## [1.0.1] - 2026-12-09

### Changed
- Aligned webhook RFC 9457 Problem Details `type` URIs with Paymos Core (`https://paymos.io/docs/errors/codes#<code>`), added static safe `detail` messages, and returned `Content-Type: application/problem+json` with `X-Content-Type-Options: nosniff` and `Cache-Control: no-store`.

## [1.0.0] - 2026-12-08

### Added
- Standalone `Paymos.Nop.Core` (`net8.0`) library with canonical HMAC-SHA256 request signing, `X-Webhook-Signature` raw-byte verifier, anti-SSRF and checkout URL validation, hardened `PaymosApiClient`, and idempotent `PaymosOrderStateMapper`.
- Native nopCommerce 4.80 (`net9.0`) `Nop.Plugin.Payments.Paymos` payment plugin (`IPaymentMethod`, `PaymentMethodType.Redirection`) supporting hosted checkout redirection for USDT, USDC, USD1, DAI stablecoins and gold-backed XAUT across 13 mainnet networks.
- Admin configuration controller and Razor view (`Admin/Paymos/Configure`) with per-store overrides, masked secrets preserved on empty submit, and webhook URL display.
- Anonymous webhook controller (`Plugins/Paymos/Webhook`) with bounded raw-byte reads, signature verification prior to JSON decode, and idempotent order status updates.
- Server-calculated full invoice refunds via `POST /v1/refunds`.
- Full xUnit conformance and security test suite (`Paymos.Nop.Tests`), nopCommerce Marketplace packaging scripts (`uploadedItems.json`), and GitHub Actions CI verifying compilation against real nopCommerce 4.80.
