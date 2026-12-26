# Connection icons v1

[ConnectionIcons.json](ConnectionIcons.json) defines key and value examples for the common Android and desktop symbol set. Each client calls its production decoder and encoder on every `saved` string and compares the output to `canonical`.

The personal preference key is `terminal:connection_icon:<uuid>` for a connection and `terminal:connection_icon:kube:<uuid>` for a cluster. They remain separate even if the UUID is identical.

A nonempty override joins the symbol and optional emoji with one vertical bar. An empty symbol selects the default for the connection kind. The explicit symbol `none` hides the base symbol. An empty override clears both parts. The common symbols are `none`, `server`, `terminal`, `database`, `cloud`, `network`, `computer` and `folder`.

An emoji can include a flag pair, modifier, variation selector, keycap or joined sequence. Preserve its code points. If only the badge is invalid, retain the valid symbol. If only the symbol is unknown, retain the valid badge. A missing separator yields the default. The negative cases in the fixture are intentional.

Newer clients may support additional symbols or `custom:` followed by Base64 PNG data. The [vault](../vault/README.md) and [backup](../backup/README.md) vectors check that these codecs preserve a custom image while changing its badge. The v1 display cases do not require all clients to draw custom images.
