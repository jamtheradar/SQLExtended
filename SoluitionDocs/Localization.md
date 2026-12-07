# Localization

The interface is English and Simplified Chinese. Which one a session runs in is the shell's UI culture — there is
no language setting, because the SSMS language pack already is that setting.

## Where a string lives

| What | Where | How it is read |
|---|---|---|
| Window and control text | `SQLExtended/Localization/en.json`, `zh-CN.json` | `Loc.Instance["Key"]` in code, `{loc:Loc Key}` in XAML |
| Messages, status lines with values | same catalogues, with `{0}` placeholders | `Loc.Instance.Format("Key", value)` |
| Menu, toolbar and shortcut text | `SsmsSchemaViewerPackage.zh-CN.vsct` | the shell merges it into a satellite `Menus.ctmenu` |
| The top-level menu the code builds | the same catalogue | `Loc.Instance.FromEnglish(caption)` |

Both catalogues are `EmbeddedResource`s, so a build cannot ship without them. The key is derived from the English
text (`L_<slug>_<sha1 of the text>[0..8]`), which is why the same sentence shares one entry everywhere and a
duplicate translation cannot appear under two keys.

## What a lookup does

`Loc` loads `zh-CN.json` when the UI culture is Chinese (`zh-Hans` and `zh-CN` are the same file — a language pack
may report either) and `en.json` for everything else, then:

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
`LogicalName="SQLExtended.Localization.<code>.json"`, and teach `Loc.Normalize` which cultures read it. Command
tables need `<code>.vsct` plus a `<code>.resx` carrier — see the `zh-CN` pair.

## What is deliberately not translated

- Object Explorer's folder names: the code matches nodes by the English names SSMS emits.
- T-SQL, and anything sent to the server.
- Session log lines and `ex.Message`.
- Snippet titles and bodies, sample SQL in tooltips, file paths, URLs, product names (`SQLExtended`, `ScriptCast`,
  `IntelliSense`).

## Where the migration stands

This branch starts with the History window, the code-built main menu and the History tool window's
caption. `LocalizationTests.No_user_visible_text_is_left_in_code` and
`No_english_is_left_in_xaml_display_attributes` only inspect files that already reference the catalogue
(`Loc.Instance` / `loc:Loc`), so a window that has not been converted yet is not reported; converting it
brings it under the guard. The last window converted flips both tests to the whole tree.
