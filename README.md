# ISO / IMG / BIN-CUE filesystem provider

Independent MNXP archive ABI 1 provider, release **1.0.0**, for hosts
**3.0.1–3.0.999**. The newer minimum host adds bounded signature probes beyond
the old 4096-byte prefix. It presents actual ISO9660/Joliet files and folders,
with create, open/list, extract, add, replace, recursive delete, buffered preview
and seekable streaming preview. It never substitutes a raw-image entry for the
filesystem contents. Implementation is internal C# and the .NET BCL; there are
no external codec/archiver packages or subprocesses in the provider.

## Supported profiles

- ISO9660 primary volumes and Joliet Unicode supplementary volumes, using
  2048-byte logical blocks, one volume, ordinary contiguous files/directories.
  Joliet names are preferred when present. ISO `;1` versions are hidden in names.
- `.iso` and `.img` with 2048-byte sectors; `.bin` or raw `.img` with Mode1/2352,
  Mode2 Form1/2352 or Mode2 Form1/2336 sectors. Every accessed raw sector's sync,
  mode and duplicate XA subheader are validated. Form2 sectors are rejected.
- CUE sheets with one BINARY companion in the same directory, one track 01,
  and one INDEX 01. Supported modes are MODE1/2048, MODE1/2352, MODE2/2352 and
  MODE2/2336. A nonzero start index or additional layout directives disables
  editing. Multiple tracks/files/sessions, audio and explicit pregaps are rejected.
- Creation writes ISO9660 plus Joliet. `.iso`/`.img` creates 2048-byte images;
  `.bin` creates raw Mode1 sectors; `.cue` creates a descriptor and uniquely
  named raw Mode1 BIN companion. Raw sector writes generate EDC and Reed-Solomon
  P/Q ECC internally. Readback does not attempt error correction or verify ECC.

Creation accepts names up to 64 UCS-2 characters, excluding ISO/Joliet reserved
punctuation and surrogate pairs. Primary compatibility aliases are generated
uniquely. Empty directories and empty files are preserved. Individual files are
limited to 4 GiB minus one byte; ISO multi-extent files are rejected. DVD/Blu-ray
capacity is supported only when the filesystem is ISO9660/Joliet, **not UDF**.

## Editing and preservation

Edits copy the original data track into a private sibling stage, preserving
unchanged sectors and file extents, append new/replaced payloads, rebuild both
directory trees/path tables, and update volume pointers and modification time.
Previous directory and deleted-file data remain in unused sectors: deletion
removes the directory entry, **not securely erases content**. Repeated edits
grow an image; no automatic compaction occurs. Existing volume descriptor fields
and file timestamps are retained; ISO compatibility aliases can be regenerated.
An ordinary primary-only ISO gains a Joliet descriptor so added Unicode names
remain accessible. Existing payloads occupying its terminator sector are moved.

Boot descriptors, nonzero system areas/hybrid partition tables, UDF bridge
descriptors, SUSP/Rock Ridge metadata, hidden/associated records, unusual file
versions and unsupported descriptor types make an image **read-only**. They are
never silently discarded by a rebuild. Rock Ridge naming/links/permissions are
not interpreted; ordinary ISO/Joliet names are used. Extended attributes,
interleaved files and multi-volume/multi-extent records are rejected. Raw images
with a CloneCD `.ccd` companion must be opened through that descriptor using
the separate CloneCD/Alcohol provider.

For an existing supported CUE, the descriptor is unchanged and only its BIN
companion is atomically replaced. New CUE creation publishes its new companion
before atomically publishing the descriptor; failed publication cleans it up.
Overwriting an old CUE preserves its previously referenced companion, which can
be cleaned up manually. No other track, subchannel or descriptor metadata is
invented or removed.

Sources and outputs reject traversal, links/reparse points, device/special
files and archive self-inclusion/hard links. Entry names use the host's limits
(250,000 entries, 4096 characters, 128 components); directory metadata totals
at most 64 MiB per tree, with at most 65,535 directories for path tables. Preview
buffers have the host's 512 MiB limit; streamed reads are bounded by entry size.
Cancellation is checked while indexing, copying, writing sectors and before
commit. Stage validation and original size/mtime checks precede atomic rename.
Extracted files are individually staged; multiple output publications are not
one transaction. Concurrent hostile directory replacement is outside this model.

## Build and verification

```sh
./build.sh
python3 tests/smoke.py
```

Default output is the single
`../MNX_Builds/ext.format.cdrom.iso-bin/linux-x64/ext.format.cdrom.iso-bin.mnxp`.
Build arguments optionally select RID, output and intermediate directories.
Windows uses `./build.ps1` with a Windows .NET 10 NativeAOT toolchain. x64 builds
use x86-64-v3/AVX2 and the sibling projects' compiler-pack minimum 10.0.14.
Windows build/runtime is unverified here. No host files are modified by building.

The single headless smoke invokes the native ABI and checks a complete member
workflow, streaming, plain ISO and raw/CUE containers, external ISO compatibility,
readonly preservation, cancellation and corrupt input. `xorriso`/`isoinfo` are
independent test oracles only, not runtime dependencies.

References:

- [ECMA-119, fifth edition](https://ecma-international.org/wp-content/uploads/ECMA-119_5th_edition_december_2024.pdf)
- [ECMA-130 CD-ROM sector coding](https://ecma-international.org/publications-and-standards/standards/ecma-130/)
- [GNU libcdio CDRWIN CUE grammar](https://libcdio.github.io/libcdio.html#CDRWIN-BIN_002fCUE-Format)

GPLv3; `LICENSE`. Original request retained in `README.txt`.

## Host compatibility and build numbering

This revision targets MNXArchiver **3.1** and `mnx` **1.4** (host contract 3.1). `mnxi` does not load archive modules. Release 1.1.0 uses an automatically incremented fourth version component from `BuildNumber.txt`; the native descriptor reports that exact assembly version. A normal project build or publish reserves a new counter. Set `PluginBuildNumber` explicitly only when reproducing an already reserved release across platforms.
