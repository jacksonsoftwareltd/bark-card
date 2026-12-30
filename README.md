# Bark Card 💳⚡

A self-hosted [Bolt Card](https://www.boltcard.org/) server that pays Lightning invoices
from a [Bark](https://second.tech/docs) wallet on Ark. No Lightning node of your own to run.

> **Early software.** All cards spend from one Bark wallet. Keep the server private and
> start with regtest or signet before using real sats.

## How a tap works

1. **Tap.** The terminal reads a fresh, authenticated `lnurlw://` link from the card.
2. **Authorise.** Bark Card verifies the tap, checks card status and per-tx / rolling 24h limits,
   and gives the terminal 60 seconds to submit one Lightning invoice.
3. **Pay.** Bark pays the invoice. The till waits for Lightning settlement before marking
   the sale paid.

Each new tap replaces the previous authorisation. Bark Card remembers the card's read
counter, spending limits and each submitted invoice hash in SQLite, even across restarts.

## Configuration

| Environment variable | Default | Purpose |
| --- | --- | --- |
| `BARK_CARD_NETWORK` | `regtest` | `regtest`, `signet`, or `mainnet` (verified against `barkd`) |
| `BARK_CARD_ORIGIN` | `http://127.0.0.1:18089` | Trusted HTTPS origin (required for `enroll`, `signet`, `mainnet`) |
| `BARK_CARD_PORT` | `18089` | Loopback HTTP port for `/card/*`, `/callback`, `/health` |
| `BARK_CARD_ENROLL_PORT` | `18090` | Loopback HTTP port for temporary `/enroll/*` listener |
| `BARK_CARD_BARKD_URL` | `http://127.0.0.1:3089/api/v1/` | `barkd` API base URL |
| `BARK_CARD_BARKD_TOKEN` | *(via Docker Compose)* | Bearer token for `barkd` (optional if running `barkd` via Compose) |
| `BARK_CARD_MIN_SAT` | `1000` | Minimum invoice amount in sats |
| `BARK_CARD_MAX_SAT` | `5000` | Default per-transaction cap in sats |
| `BARK_CARD_DAILY_MAX_SAT` | `25000` | Default rolling 24h cap in sats |
| `BARK_CARD_STATE_DIR` | `.state` | Directory for SQLite state and recovery JSON backups |

## Card management

```sh
dotnet run -- cards list
dotnet run -- cards freeze <id-prefix>
dotnet run -- cards unfreeze <id-prefix>
dotnet run -- cards limit <id-prefix> <max-tx-sat> <max-day-sat>
dotnet run -- cards wipe-qr <id-prefix>
```

Freezing a card immediately invalidates any in-flight tap challenge. `wipe-qr` writes a
`0600` QR image from `.state/recovery/` for Bolt Card Programmer's Reset Keys screen.

## Run locally

You'll need the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0), Docker Compose
and an existing regtest Docker network with an Ark server (`captaind:3535`) and Esplora
(`electrs:3002`). Run these commands from the repository root. Set `REGTEST_NETWORK` in
your shell or Compose `.env` file if your network isn't called `ark-regtest_default`.

**First run only:** create a separate Bark 0.9.3 wallet with a fresh volume (`barkd` stopped),
start the daemon, fund the wallet with regtest Ark sats, and start the issuer.

```sh
dotnet restore --locked-mode
docker compose run --rm -T --entrypoint bark barkd create --quiet --no-logfile \
  --regtest --ark http://captaind:3535 --esplora http://electrs:3002 >/dev/null
docker compose up -d
dotnet run -- wallet --address
```

Send regtest Ark sats to the printed address, then check the balance and start the issuer:

```sh
dotnet run -- wallet --sync
dotnet run -- serve
```

**On subsequent runs:** reuse the wallet volume and `.state/` directory. For physical
cards, set `BARK_CARD_ORIGIN` to the same HTTPS origin used when programming them.

```sh
docker compose up -d
dotnet run -- serve
```

To stop, press Ctrl+C and run `docker compose stop`. This keeps the wallet intact.
Only share `REGTEST_NETWORK` with trusted containers: they can reach the authenticated wallet API.

## Test a payment

Without a physical card, use `dotnet run -- demo` in a second shell. It prints a simulated
tap URL and the same link encoded as a bech32 LNURL. Present **one** to a local regtest
LNURL-withdraw client. Treat both as private: the software card spends from the test wallet.

After any tap payment, reconcile Bark's send ledger against local state:

```sh
dotnet run -- status
```

`paid` confirms settlement. For `pending` or `submitted`, check both wallets before
retrying. Running `status` again never resends the payment.

## Physical cards

Use a known unprovisioned **NTAG 424 DNA**, [Bolt Card Programmer](https://github.com/boltcard/bolt-card-programmer)
and any LNURL-withdraw compatible NFC POS terminal.
Both the programmer and till need trusted HTTPS. A private network (e.g. Tailscale Serve) is
enough; no VPS required. An empty NFC message doesn't prove the card still has its factory keys.
For an issuer-managed card, follow the original issuer's reset procedure first.

<details>
<summary>Experimental setup and recovery</summary>

Use a stable private hostname, never the demo's loopback address. Disable request logging,
caching and analytics on the reverse proxy. Check HTTPS on both devices before writing.

| Route | Local service | Access |
| --- | --- | --- |
| `/card/*`, `/callback` | `127.0.0.1:18089` | Till and programmer |
| `/enroll/*` | `127.0.0.1:18090` | Programmer only, during setup |
| Wallet API | `127.0.0.1:3089` | Never proxy |

1. Set `BARK_CARD_ORIGIN` in both shells to your HTTPS origin, e.g. `https://card.example.org`.
   Restart `dotnet run -- serve` and run `dotnet run -- enroll` in the second shell.
2. Scan `.state/program.png` privately. The QR works once and expires after two minutes.
   The server saves the five keys in `.state/recovery/` before sending them to the programmer.
3. Back up the recovery file securely offline. Hold the card still until programming finishes.
   If interrupted, keep the file and check the programmer's status before retrying.
4. Stop the enrollment command with Ctrl+C and remove the enrollment route. The listener
   also shuts down automatically after two minutes.

UID randomisation stays off. If the programmer doesn't supply a UID, the first authenticated
tap binds the card. Keep QR codes, tap URLs, logs and wallet data private. `.state/` holds
**unencrypted test keys** and replay counters. Don't publish, delete or roll it back.

</details>

## Tests

```sh
dotnet restore tests/BarkCard.Tests.csproj --locked-mode
dotnet test tests/BarkCard.Tests.csproj -c Release --no-restore
```

No hardware or running wallet needed. Tests cover [NXP's example tap](https://www.nxp.com/docs/en/application-note/AN12196.pdf),
Bolt Card Programmer 0.7.0 requests, invoice limits, replay protection and late settlement.

## Contributing and security

Contributions are welcome via pull requests - see [CONTRIBUTING.md](CONTRIBUTING.md).
To report a vulnerability privately, see [SECURITY.md](SECURITY.md).

## Licence

[MIT](LICENSE)