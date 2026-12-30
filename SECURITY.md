# Security Policy

## Reporting a vulnerability

Please do not report security vulnerabilities in public issues or pull requests. This includes issues affecting card keys, enrolment, replay protection, spending limits, payment settlement, wallet access, or funds safety.

Report privately using either:

1. [GitHub private vulnerability reporting](https://github.com/jacksonsoftwareltd/bark-card/security/advisories/new).
2. Encrypted email to `jacksonsoftware@proton.me` using the key below.

### GPG key

- **Fingerprint:** `BBC9 0334 1331 8299 8B75 469B 3B80 AF6E A417 292E`
- **Key ID:** `3B80AF6EA417292E`
- **Public key:** <https://github.com/jacksonsoftwareltd.gpg>

Verify the fingerprint before using the public key.

### What to include

Include the affected version, network, reproduction steps and potential impact. Do not include real recovery phrases, private keys, card secrets, tap URLs, or wallet data; use test data instead.

We will acknowledge reports as promptly as possible and coordinate a fix before disclosure.

## Supported versions

Bark Card is early-stage software. Security fixes are applied to the `main` branch.