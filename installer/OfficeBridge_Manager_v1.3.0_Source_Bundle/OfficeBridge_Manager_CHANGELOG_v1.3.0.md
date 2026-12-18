# v1.3.0
- Added wizard-native Windows destination profile creation.
- Added SHA-256-gated offline Xray ZIP installation for Windows and Debian/Ubuntu VPS.
- Added PE/ELF architecture validation before installing offline binaries.
- Added Caddy site-block generation from enabled domain profiles; preserves existing editor content.
- Documented Caddy-managed ACME certificate issuance/renewal requirements.
- Added additive UFW allow rules with pre-state checks and rollback of only rules added in the failed run.
- Explicitly leaves iptables/nftables, X-UI, existing inbound listeners, and unrelated firewall rules untouched.
