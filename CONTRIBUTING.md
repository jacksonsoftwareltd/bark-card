# Contributing to Bark Card

Contributions are welcome via pull requests.

## Before you start

- Open a pull request directly for small fixes or documentation improvements.
- Open an issue first for substantial changes, particularly to card enrolment, payment handling, or wallet integration.
- Report security vulnerabilities privately - see [SECURITY.md](SECURITY.md).

## Development workflow

1. Fork the repository and create a branch from `main`.
2. Install the .NET 10 SDK and run the existing tests:

   ```sh
   dotnet restore tests/BarkCard.Tests.csproj --locked-mode
   dotnet test tests/BarkCard.Tests.csproj -c Release --no-restore -warnaserror
   ```

3. Keep changes focused and add tests where appropriate.
4. Open a pull request against `main`. Explain the change, how it was tested, and any impact on payments, card provisioning, limits, replay protection, or wallet access.

See the [README](README.md) for the regtest setup and physical card requirements. The unit tests do not require a card or running wallet.

## Safety

- Use regtest or signet for development. Do not test unverified changes with mainnet funds.
- Never share recovery phrases, card keys, reset QR codes, tap URLs, wallet credentials, databases, or `.state/` contents in issues, pull requests, or logs.

## Licence

Contributions are licensed under the repository's [MIT licence](LICENSE).