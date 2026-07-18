# Supply-Chain Security

Tapal's public App repository uses layered source and release controls:

- all third-party GitHub Actions are pinned to immutable commit hashes;
- REUSE 3.3-compatible metadata associates tracked content with SPDX license
  and copyright information;
- pull requests receive dependency vulnerability and denied-license review;
- every push audits all existing direct and transitive NuGet packages against
  current vulnerability metadata;
- CodeQL analyzes the desktop/shared C# graph on pushes, pull requests, and a
  weekly schedule;
- Gitleaks scans complete Git history for accidental secret disclosure;
- release tags publish a reference self-contained artifact, SPDX JSON SBOM,
  and SHA-256 manifest;
- GitHub artifact attestations bind the package, SBOM, and checksum manifest to
  the workflow identity through signed provenance.

Repository scanning supplements, but does not replace, GitHub secret scanning,
push protection, protected branches, required reviews, and protected release
environments. Maintainers configure those controls when the public remote is
created because they cannot be enforced by committed source alone.
