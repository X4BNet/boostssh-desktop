# Connection emoji

BoostSSH Desktop embeds the unmodified [Noto Color Emoji 2.057](https://github.com/googlefonts/noto-emoji/tree/3f09871afd5de7289104b2feb6192f5c196af32a/2D/fonts) from Google. Copyright 2022 Google Inc. The [SIL Open Font License 1.1](OFL.txt) is available in the icon picker under **Emoji licenses**.

The file `NotoColorEmoji.ttf` has SHA-256 `15671215ab769fdc7162a045d56fd7d7e477c51b04e6b3c761d914d8fdd6cc44`. It is loaded as an Avalonia application resource. No system font installation or download is needed.

The [offline catalog](../../../assets/emoji-search/) uses Unicode and CLDR data. Its source versions and license are listed in [third-party notices](../../../THIRD_PARTY_NOTICES.md). When updating the catalog, run `EmojiCatalogTests`, `EmojiRenderingTests` and `BadgeRenderingTests`. Every entry in the shared English index must survive a vault round trip and shape as a single visible glyph. Check a flag, a joined family and a skin tone in the packaged Windows app before updating the catalog count.
