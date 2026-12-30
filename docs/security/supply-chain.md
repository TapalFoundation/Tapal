# Supply-Chain Security

Tapal's public App repository uses layered source and release controls:

- all third-party GitHub Actions are pinned to immutable commit hashes;
- REUSE metadata declares a default Apache-2.0 annotation and named
  third-party notice overrides. The mixed Skia upstream notices remain
  unclassified, so final license attribution is still open;
- pull requests receive dependency vulnerability and denied-license review;
- pushes to `main` and pull requests audit direct and transitive NuGet packages in
  `Tapal.Desktop.slnx`; mobile-only host packages and native dependencies
  still need separate final review;
- CodeQL analyzes the desktop/shared C# graph on pushes to `main`, pull
  requests targeting `main`, and a weekly schedule;
- Gitleaks scans complete Git history for accidental secret disclosure;
- the manually dispatched `supply-chain-release.yml` workflow prepares a
  Linux development reference artifact, SPDX JSON SBOM, and SHA-256 manifest
  on a non-tag ref. Its source does not currently publish release-tag
  packages or GitHub artifact attestations.

Release-package SBOMs, attestations, exact artifact binding, and published
workflow proof remain open gates. The development reference is not a
cross-platform release provenance claim.

Repository scanning supplements, but does not replace, GitHub secret scanning,
push protection, protected branches, required reviews, and protected release
environments. Maintainers configure those controls when the public remote is
created because they cannot be enforced by committed source alone.
