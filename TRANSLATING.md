# Translating Ashen Riders

1. Copy `mods/AshenRiders/locale/en.json` into the same folder and name the copy after the language selected in Meitou. Use a language code such as `de.json` or a language and region such as `pt-BR.json`.
2. Save as UTF-8. Translate the values on the right. Keep all keys on the left unchanged. Preserve JSON quotes and commas.
3. Keep placeholders such as `{0}` and `{1}`. You can change their order. In `Replace`, the first name belongs to the previous rider and the second to the new rider. In `Assigned` and `Removed`, they are the rider and the animal. Use `\n` for line breaks.
4. Restart Meitou with that language selected. Check the character menu, the squad and portrait tooltips, assignment notices and mod settings.

The game language `pt_BR` loads English first, then `pt.json`, then `pt-BR.json`. An absent file or missing string uses the previous language in that chain. A malformed JSON file is skipped. Keep `en.json` installed. No compiler is required.

Animal and item names come from the game and their respective mods. Never change record IDs, the assembly name, or `meitou.json` for a translation.
