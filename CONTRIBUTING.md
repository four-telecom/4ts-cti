# Contributing

Contributions are welcome – bug reports, tests with other Vodia versions, fixes.

* **Pull requests** are reviewed by a member of the project team before they are merged (see the team roles in the [code signing policy](CODE_SIGNING_POLICY.md)). The `main` branch is protected; the automated tests (`.github/workflows/build.yml`) must pass.
* **No secrets, no personal data** in commits, issues or test data: no passwords, session tokens, real phone numbers, PBX host names or Windows SIDs of real users. Use `pbx.example.com`, extension `101`/`205` and numbers like `+43 1 2345678`. The repository's configuration files must never contain a password (the program rejects such files).
* **Security issues** are reported privately as described in [SECURITY.md](SECURITY.md), not in public issues.
* By contributing you agree that your contribution is licensed under the [Apache License 2.0](LICENSE).

---

**Deutsch:** Beiträge sind willkommen. Pull Requests werden vom Projektteam geprüft, bevor sie übernommen werden. Bitte keine Passwörter, echten Rufnummern, Anlagennamen oder Benutzer-SIDs in Commits oder Testdaten. Sicherheitslücken bitte vertraulich melden (siehe [SECURITY.md](SECURITY.md)).
