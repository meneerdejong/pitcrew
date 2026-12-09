# Local Linux package licence inventory

This read-only tool records the NuGet packages named in a built Linux bundle's
`.deps.json`, their locally cached NuSpec licence metadata, and which runtime
assets actually match the bundle byte for byte. It never downloads packages,
changes the bundle, publishes anything, or overwrites an existing report.
The saved cache source contains only its HTTP(S) origin; userinfo, path, query
and fragment are omitted. NuSpec URLs omit userinfo, query and fragment.

```sh
python3 tools/linux-license-inventory/inventory.py \
  --deps /absolute/bundle/PitCrew.Linux.deps.json \
  --bundle /absolute/bundle \
  --package-root "$HOME/.nuget/packages" \
  --archive /absolute/local-test-package.tar.gz \
  --output /absolute/new-report.json
python3 -m unittest discover -s tools/linux-license-inventory
```

The report distinguishes NuGet's `contentHash` from the signed archive's raw
SHA-512. It compares each with the corresponding local metadata; neither is an
independent signature, source or licence verification. NuGet documents why
these two hashes can differ for signed packages in its
[metadata design](https://github.com/NuGet/Home/wiki/Nupkg-Metadata-File).
The optional archive check streams the tarball without extracting it and reports
missing, different or duplicate copies of the inventoried assets and `.deps.json`.

This is an aid to a manual review, not an SBOM or a licence-clearance tool.
NuSpec declarations are supplied by package publishers. Missing licence metadata
does not establish the absence of a licence, and a licence expression does not
prove the required copyright and notice texts are included. Runtime packs,
vendored native libraries, embedded web assets, fonts, voices, system libraries,
dependencies contained inside native binaries and distribution-specific rules
are not covered. Absence of an asset from the bundle is explicitly reported,
not silently treated as proof that the package is unused.

`stage_file_licenses.py` complements this inventory: for a package with an
actual byte-matched bundled asset, it copies the licence file declared by NuSpec
or, for SPDX-expression packages, a single conventional root licence file if
present. It verifies the local cache metadata, checks the file inside the
`.nupkg` against the extracted copy, compares the NuSpec with the package
archive, and stages the unchanged file plus an index identifying how it was
selected. The test-package
builder runs this before creating its archive. A missing or conflicting input
stops packaging; existing destination files are never overwritten. This does
not establish whether those files cover embedded native components, nor
does it cover packages that have no such file or make a test package redistributable.
The builder currently requires the restore to name exactly one NuGet package
root; a multi-root restore is refused until it can be resolved unambiguously.
The destination must be below the bundle and existing parent components may not
be symlinks. These path-based checks do not prevent a concurrent process with
the same user ID from swapping a path between checking and use.

`stage_upstream_evidence.py` is a separate, offline step for the seven exact
packages recorded in `upstream-evidence.json`. Their unmodified source texts
are checked in under `upstream/`; the manifest records each immutable upstream
revision, URL, text digest and the strength of the package-to-source link.
The step requires the exact NuGet ID/version, local archive hash, NuSpec hash,
and both archived and bundled DLL hashes before copying anything. It writes a
separate `Licenses/UpstreamEvidence` index with `upstream-version-evidence`
selection, never pretending these texts were declared in the NuSpec. A changed
or missing pinned package, binary, metadata or text stops the test build until
the evidence is reviewed and updated deliberately. No network is used during
staging; local hashes do not independently authenticate a package or prove it
was built from the cited source. In particular, the serializer NuSpec does not
itself identify its upstream project. These supplementary files do not establish
complete licence or notice coverage, and the resulting package remains local
test material, not a public release.

`stage_runtime_notices.py` handles the self-contained Linux x64 .NET 10 runtime
pack separately. It requires the bundle's runtimeconfig and deps to agree on one
runtime-pack version, verifies local NuSpec and archive consistency, and requires
the manifest's runtime/native asset sets to match the untrimmed pack. It checks
each asset against both the archive and the bundle before copying `LICENSE.TXT`
and `THIRD-PARTY-NOTICES.TXT` unchanged. The runtime pack's own two framework
JSON files are deliberately excluded and must not be present in the bundle.
The staged index records the selected version and hashes. A missing, linked,
ambiguous or changed input fails the local package build; an I/O failure can
leave a partial staging directory but does not publish a completed archive.
This is not independent package authentication, does not prove source-to-binary
provenance, and does not cover the separately generated apphost or other native
dependencies. Additional licences and notices remain to be reviewed.

`stage_expression_templates.py` separately records parsed NuSpec copyright
metadata and copies generic SPDX MIT or Apache-2.0 texts for expression-based
packages with byte-matched bundled assets. Unsupported expressions fail the
test package build until reviewed. The MIT text includes SPDX's placeholders;
these generic templates are **not** the original package licence files. A blank
NuSpec copyright field remains blank. A populated field and licence expression
are publisher metadata, not verification of complete copyright or NOTICE files,
embedded native components, or the exact original text. The templates are pinned
to SPDX licence-list-data tag `v3.26.0`, commit
`8a04f0303d95c4f932210b118588c662665bd383`. Each package's NuSpec and shipped
assets are checked against its local archive and bundle before output. Cache
hashes do not independently authenticate the package. Like the other staging
helpers, path checks are not a defence against concurrent same-user path swaps;
partial output can remain after I/O failure. This is still a local test package.

`audit_sqlite_release.py` is an optional, read-only investigation for the exact
System.Data.SQLite 1.0.118 source and official NetStandard release archives. It
does not download them: the caller supplies those archives, the corresponding
local NuGet archive and an existing bundle. It checks the SHA-1 hashes published
on the upstream release page, the additionally pinned SHA-256 hashes, all ZIP
member bytes, and both bundled SQLite DLLs. The only allowed extra NuGet member
is its unverified signature file. It also checks the source relationship to the
contrib extension and the bundled native registration symbol using `nm`.

```sh
python3 tools/linux-license-inventory/audit_sqlite_release.py \
  --source-archive /path/to/sqlite-netFx-source-1.0.118.0.zip \
  --official-package /path/to/Stub.System.Data.SQLite.Core.NetStandard.1.0.118.0.nupkg \
  --nuget-package /path/to/stub.system.data.sqlite.core.netstandard.1.0.118.nupkg \
  --bundle /path/to/existing/local/bundle
```

These checks connect the bundle to upstream's published archive, not to a
reproducible source build; they do not verify the NuGet signature. The upstream
copyright page makes a project-wide statement, but independent provenance and
rights evidence for the included contrib extension remain open. This audit does
not establish licence or notice clearance.
