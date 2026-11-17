# Cascadia Mono SemiBold font provenance

- Upstream project: https://github.com/microsoft/cascadia-code
- Release: `v2407.24` (2024-11-27)
- Release page: https://github.com/microsoft/cascadia-code/releases/tag/v2407.24
- Release asset: `CascadiaCode-2407.24.zip`
  - URL: https://github.com/microsoft/cascadia-code/releases/download/v2407.24/CascadiaCode-2407.24.zip
  - SHA256: `e67a68ee3386db63f48b9054bd196ea752bc6a4ebb4df35adce6733da50c8474`
  - Size: 150,454,761 bytes
- Font file inside the official zip: `ttf/static/CascadiaMono-SemiBold.ttf`
  - Repository path: `src/Shared/Assets/Fonts/CascadiaMono-SemiBold.ttf`
  - SHA256: `8e04c1b811913a20773a3761d8994f15efe3029509c8d0556d74ae989558146d`
  - Size: 581,840 bytes
  - This is the **official static** file, not a generated instance. No font tool modified the
    binary. `fontTools` was used read-only to inspect the name table and OS/2 weight.
- Internal metadata (read with fontTools 4.68.0):
  - nameID 1 (Family): `Cascadia Mono SemiBold`
  - nameID 2 (Subfamily): `Regular`
  - nameID 4 (Full name): `Cascadia Mono SemiBold`
  - nameID 6 (PostScript): `CascadiaMono-SemiBold`
  - nameID 16 (Typographic Family): `Cascadia Mono`
  - nameID 17 (Typographic Subfamily): `SemiBold`
  - OS/2 `usWeightClass`: **600**
  - `fvar` table: absent (static instance)
- License: SIL Open Font License 1.1, copied unmodified from
  https://raw.githubusercontent.com/microsoft/cascadia-code/v2407.24/LICENSE
  - Repository copy: `src/Shared/Assets/Fonts/LICENSE-CascadiaCode.txt`
  - SHA256: `51882cd3cdba4e16f220f44ddb08a635c38c44ea6e0975db2574f4be6f958238`
  - The font is redistributed unmodified; the reserved name clause therefore does not rename or
    modify the font.

This asset exists only to provide the real 600 static face for the design's `Cascadia Mono`
MonoStrong text. Normal `Mono` and Keycap remain 400 and use the system stack.
