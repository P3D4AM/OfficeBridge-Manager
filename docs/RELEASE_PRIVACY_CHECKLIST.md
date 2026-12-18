# Release Privacy Checklist

**Purpose:** this checklist gates every public release of OfficeBridge Manager. The product must run on ANY user's VPS, network and domain — not just the author's infrastructure. No personal infrastructure data may ever ship in the repo, the build output, the installer or the release assets.

> History is NOT rewritten and existing releases are NOT deleted. If private values exist in old commits or old binaries, they are only *reported* (type and location), never re-published in new files.

## 1. Values that must NEVER appear in the tree / build / release

| # | Category | Example of what to look for |
| --- | --- | --- |
| 1 | Real public VPS IP | any address that is not RFC 5737 (203.0.113.0/24, 198.51.100.0/24), RFC 1918 doc ranges, or `127.0.0.1` |
| 2 | Real office LAN IPs / hostnames | e.g. `192.168.1.x` machines of the author |
| 3 | Real domain / subdomains | anything that is not `*.example.com`/`.test`/`.invalid` |
| 4 | Real CRM / internal service names | any product-identifying name |
| 5 | UUIDs / credentials / secrets | any fixed UUID, password, key |
| 6 | Real certificate paths | author's `cert` symlinks (generic: `/etc/ssl/officebridge/fullchain.pem`) |
| 7 | Private port choices | the author's historical production port |
| 8 | Internal app paths | e.g. a specific web-app redirect location |
| 9 | Defaults in code | product defaults must be EMPTY for host/domain/internal-service/TLS paths — collected in the first-run wizard |
| 10 | Docs/tests/fixtures/examples | must use the public sample table below |

## 2. Public sample values (docs, tests, fixtures ONLY)

| Field | Sample |
| --- | --- |
| VPS | `203.0.113.10` |
| Internal service | `192.168.10.20:8080` — name: "Internal Web Service" |
| Domain | `office.example.com` |
| Certificate | `/etc/ssl/officebridge/fullchain.pem` |
| Fake UUIDs | all-zero / sequential RFC-safe UUIDs |

Never replace private values with *look-alike* fake values — replacements must be genuinely public (reserved documentation ranges).

## 3. Automated checks before release

Run and require green:

```
grep -rn "<real values>" src/ docs/ installer/ scripts/ .github/   # must be empty
dotnet test OfficeBridgeManager.sln -c Release                       # includes the GenericDefaults tests
dotnet publish src/OfficeBridgeManager.App/OfficeBridgeManager.App.csproj -c Release -r win-x64 --self-contained true
grep -rIn "<real values>" <publish-output>/                          # the binaries must be clean too
```

Guard tests in the suite (`GenericDefaultsTests`) assert the constants file and the settings defaults carry no private values.

## 4. History handling

- DO NOT rewrite history; DO NOT delete existing tags/releases.
- Before publishing a NEW release, scan the CURRENT TREE and NEW ARTIFACTS only.
- If private values remain in old commits/binaries, record only their **type and location** (e.g. "public IP in v0.1.0 baseline commit binaries") in the release notes — never the values themselves.

## 5. Release gate

A public/test release may be published only when:

- [ ] Tree scan (step 3) is clean.
- [ ] `GenericDefaultsTests` pass (defaults empty of personal values).
- [ ] Published artifacts scanned clean.
- [ ] Settings migration from the previous version verified (no data loss; `.legacy` backup created).
- [ ] All unit/integration tests pass; CI green on `develop`.
- [ ] No credentials/secrets in code, logs, exceptions, reports or exports.
- [ ] CHANGELOG/release notes contain no private values (types/locations only, if applicable).
