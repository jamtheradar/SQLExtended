# Localization

The interface is English and Simplified Chinese. Which one a session runs in is the shell's UI culture — there is
no language setting, because the SSMS language pack already is that setting.

## Where a string lives

| What | Where | How it is read |
|---|---|---|
| Window and control text | `SQLExtended/Localization/en.json`, `zh-CN.json` | `Loc.Instance["Key"]` in code, `{loc:Loc Key}` in XAML |
| Messages, status lines with values | same catalogues, with `{0}` placeholders | `Loc.Instance.Format("Key", value)` |
| The top-level menu the code builds | the same catalogue | `Loc.Instance.FromEnglish(caption)` |

Both catalogues are `EmbeddedResource`s, so a build cannot ship without them. The key is derived from the English
text (`L_<slug>_<sha1 of the text>[0..8]`) or names what it is for (`History_Count`). Prefer one key per
English sentence: two keys for the same sentence get translated apart and one window ends up showing both, so
`LocalizationTests.One_english_sentence_has_one_translation` fails when their translations differ.

## What a lookup does

`Loc` loads `zh-CN.json` when the shell's UI culture (`CultureInfo.CurrentUICulture`) is Simplified Chinese —
`zh-Hans`, `zh-CN`, `zh-SG`; a language pack may report any of them — and `en.json` for everything else, Traditional
Chinese included until it has its own file. The Windows regional format (`CurrentCulture`) does not count: an
English SSMS on a machine with Chinese regional settings stays English, like the shell around it. Then:

1. the loaded language's entry for the key;
2. English's entry for the same key;
3. the key itself.

The middle step is what lets a translation land feature by feature; the last one never reaches a user, because
`LocalizationTests` fails the build when code or XAML names a key English does not have.

**XAML text is fixed when the window loads.** `{loc:Loc}` hands the property a `string`, not a `Binding`: WPF only
builds a binding for its own `{Binding}` markup extension, and an extension returning a `Binding` has the object
itself assigned to the property — `ArgumentException: "…Binding" is not a valid value for property "Title"`. With
no language switch in the product there is nothing to re-bind.

## Adding a string

1. Add the English text to `en.json` (and its translation to `zh-CN.json`).
2. Use `Loc.Instance["…"]` / `Loc.Instance.Format("…", …)` in code, `{loc:Loc …}` with `xmlns:loc` in XAML.
3. Run `LocalizationTests`.

Placeholders are positional and the translation may reorder them; it must not drop one that carries a value
(`{0} script{1}` may drop `{1}` — English uses it for the plural `s` — but `{1}` in `{0} rows on {1}` may not).

## Adding a language

Add `<code>.json` to `SQLExtended/Localization`, list it in `SQLExtended.csproj` as an `EmbeddedResource` with
`LogicalName="SQLExtended.Localization.<code>.json"`, and teach `Loc.Normalize` which cultures read it.

## The command table stays English, for now

The right-click menus, their tooltips and the command names under Tools > Options > Keyboard come from
`SsmsSchemaViewerPackage.vsct`, which is not translated. The top-level SQLExtended menu is not affected: SSMS 22 shows
the one `MainMenuService` builds in code, and that goes through the catalogue.

A translated `.vsct` was tried in the first localization pull request and taken out. The VSSDK will not build a
neutral `Menus.ctmenu` and a `zh-CN` one side by side (`VSSDK1006: Two cto files have the same resource name`); the
documented pattern makes every table culture-specific, English included, which takes the menus away from SSMS in any
language without a table of its own. It also meant a second 1000-line copy of the command table to keep in step with
every new command. Doing it properly needs a way round both, and a Chinese SSMS to check it on.

## What is deliberately not translated

- Object Explorer's folder names: the code matches nodes by the English names SSMS emits.
- T-SQL, and anything sent to the server.
- Session log lines and `ex.Message`.
- Snippet titles and bodies, sample SQL in tooltips, file paths, URLs, product names (`SQLExtended`, `ScriptCast`,
  `IntelliSense`).

## Where the migration stands

This branch starts with the History window, the code-built main menu and the History tool window's
caption. The Settings dialog follows: its tab labels, field captions, tooltips, the messages its code
shows, the schema-cache status bar at every producer and the file-dialog filters. Its tabs carry a stable
`Tag` (`Snippets`, `History`, …) because `SettingsCommand` opens one by tag — the header is localised, so
matching on it would stop finding the Snippets tab in any non-English UI. `TxtCacheStatus` renders
`CacheState` through the `CacheState_*` keys rather than the enum name.
`No_chinese_entry_is_an_untranslated_copy_of_english` checks every entry already. `LocalizationTests.No_user_visible_text_is_left_in_code` and
`No_english_is_left_in_xaml_display_attributes` only inspect files that already reference the catalogue
(`Loc.Instance` / `loc:Loc`), so a window that has not been converted yet is not reported; converting it
brings it under the guard. The last window converted flips both tests to the whole tree.
