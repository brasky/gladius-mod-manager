# Title menu research

The Windows release (package 2612.708.1100.0, title `4C410008`) can display a list of installed mods in the Credits screen. Adding a menu label alone leaves the new item inactive.

## Menu resources

The installed package and the original GMM backup each contained 26,558 BEC entries. The following names and identifiers resolved on both.

| Input | Finding |
| --- | --- |
| data/menu/main.mnu | Same 137-byte definition with NewGame, LoadGame and Options |
| data/config/ui.txt | Same 2,707-byte resource containing colors and help strings |
| data/font/font.ptx | Font texture bundle. Atlas image data alone does not establish glyph metrics |
| BEC entry 0xcd3033c7 | Six candidate main-menu tiles, main1.tga through main6.tga. Each was 4x wider and taller in this modded installation |
| data/script/bin/school.scb | Same compiled content on both copies. It provides no verified title-screen entry point |

The tile sizes suggest a 640 × 384 mosaic in the original game and 2560 × 1536 in the modified copy. The crop and layout remain unverified.

The read-only resource test checks menu and font resources, texture records and pixel bounds. Set the environment variable to your package header.

```powershell
$env:GMM_ORIGINAL_PACKAGE = 'C:\Games\Gladius\Content\Game\DefaultPackage'
dotnet test tests/Gladius.Formats.Tests --filter FullyQualifiedName~LocalMenuAssetTests
```

## Local archive comparison

A temporary archive reproduced the four installed content mods in load order, excluding the native demo and generated FAQ. The comparison matched decompressed entries by BEC hash.

| Measurement | Result |
| --- | ---: |
| Texture Remaster files | 539 |
| Script Text / Skip Intro / Fast Cutscenes patches | 3 / 2 / 44 |
| Distinct replacement entries | 564 |
| Conflicts reported by ModBuilder | 0 |
| Original archive bytes | 472,020,992 |
| Rebuilt archive bytes | 725,876,639 |
| Entries matching intended output | 26,558 of 26,558 |
| Entries matching live installation | 26,557 of 26,558 |

The sole difference was the generated `data/config/faq_eng.csv`, hash `27b5b786`. Rebuilding and comparing the entries took about 47 seconds.

## Menu behavior

The 20 menu definitions examined include names, labels, descriptions, titles and flags. None contained a script callback. Five of the 1,945 compiled scripts mention `MainMenu`. None of those five mention `CreateTalkBox`.

The Credits screen (flow `0x16`) renders text from `data/config/gladius.crd`. Replacing the opening lines with a mod list and triggering the Credits flow during a live test displayed the list in the game's own style.

A new `Mods` entry in `data/menu/main.mnu` appeared at the bottom of the main menu. The selection handler at `0xFE2B0` maps fixed names to action codes at `menu+0x30`. It recognizes `NewGame`, `LoadGame`, `Options` and `MP`, and ignores unknown names. The debug menu recognizes `Credits`, but no equivalent binding has been verified in the main menu.

## Port compatibility

The Windows executable reports build 5558 in all eight library records. The [native port](https://github.com/phobos665/gladius-recomp/tree/2a9e4e18cfb82c1e1ce228055161a749e6125515) targets build 5659. Compatibility with this edition remains unverified.
