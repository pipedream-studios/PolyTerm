# Using KeePass with PolyTerm

PolyTerm reads connection passwords from a running KeePass 2 through the **KeePassRPC** plugin, the
plugin the Kee browser extension uses. It only reads: it lists entries and reads the username and
password of the entry a connection uses. It never writes to the database.

**KeePass is offered on Windows only.** On macOS and Linux, use [KeePassXC](keepassxc.md), which can open
the same database file. It's offered on Windows too.

A KeePass choice saved on macOS or Linux by an earlier version counts as no vault. Vault Provider then
selects KeePassXC, and a connection that uses a KeePass entry asks you to choose its credential again.

## What you need

- **KeePass 2** with the **KeePassRPC** plugin (`KeePassRPC.plgx` from
  [KeePassRPC's releases](https://github.com/kee-org/keepassrpc/releases), in KeePass's `Plugins` folder).
  PolyTerm was tested with KeePass 2.62 and KeePassRPC 2.0.2 on Windows.
- **KeePassRPC's port.** KeePassRPC listens on `localhost:12546` unless it was set otherwise in
  KeePass under **Tools → KeePassRPC (Kee) Options**. PolyTerm's port setting is in
  **View → Vault Provider…** and must match.
- **KeePass set up to accept PolyTerm** (below). This is needed once per KeePass install.

## Letting KeePassRPC accept PolyTerm

KeePassRPC only accepts connections from browser extensions until KeePass's settings allow other
clients. Without this, pairing fails with "KeePass refused PolyTerm's connection". KeePassRPC's options
window has no setting for it: the list of accepted clients is a hidden KeePass setting,
`KeePassRPC.webSocket.permittedOrigins`. This is the way Kee's staff document for clients other than
their browser extension, in the Kee forum post
[Configuring KeePassRPC permitted websocket origins](https://forum.kee.pm/t/configuring-keepassrpc-permitted-websocket-origins/3041).

1. **Close KeePass.** It saves its settings when it closes, so changes made while it's open are lost.
2. **Open `KeePass.config.xml` in a text editor.**

   | KeePass | Where the file is |
   | --- | --- |
   | Installed | `%APPDATA%\KeePass\KeePass.config.xml` |
   | Portable | Next to `KeePass.exe` |

   If it isn't there yet, start and close KeePass once.
3. **Add this inside the `<Custom>` element.** If there's no `<Custom>`, add `<Custom></Custom>` just
   inside `<Configuration>` first.

   ```xml
   <Item>
     <Key>KeePassRPC.webSocket.permittedOrigins</Key>
     <Value>resource://gre-resources,ms-browser-extension://,safari-web-extension://,moz-extension://,chrome-extension://,polyterm://</Value>
   </Item>
   ```

4. **Save the file and start KeePass.**

The pairing dialog shows the same steps, with buttons to copy the item or open `KeePass.config.xml`.

- **Keep the browser origins.** Setting this replaces KeePassRPC's built-in list (everything before
  `polyterm://`), so leaving them out stops the Kee browser extension from connecting.
- **No spaces or quotes** in the value: KeePassRPC splits it on commas and doesn't trim, so either
  breaks the first or last origin.
- **Already set for another client?** Add `,polyterm://` to the end of your existing value.

PolyTerm connects with the origin `polyterm://app`. PolyTerm could instead claim to be a browser
extension, which KeePassRPC accepts without set-up, but Kee doesn't endorse that, and it would break
if KeePassRPC ever checked exact extension IDs.

## Pairing

1. In **View → Vault Provider…**, choose **KeePass**, check the port, and click **Pair with KeePass…**.
2. KeePass shows a window with a code. Type that code into PolyTerm's dialog and click **Confirm**.
3. Click **Save**, then restart PolyTerm.

PolyTerm keeps the resulting key in its own database (`KeePassPairingStore`) and uses it to connect
from then on, without asking again. **Forget Pairing** in Vault Provider removes PolyTerm's copy of
the key (it does not remove the client entry inside KeePass). Note that KeePassRPC returns entries
from every group, including KeePass's Recycle Bin.

## When pairing fails

| PolyTerm says | Why | What to do |
| --- | --- | --- |
| Could not reach KeePass | Nothing answered on the port: KeePass isn't running, KeePassRPC isn't loaded, or it uses another port | Start KeePass, check **Tools → KeePassRPC (Kee) Options**, then **Try Again** |
| KeePass refused PolyTerm's connection | KeePassRPC isn't set up to accept PolyTerm | Follow [Letting KeePassRPC accept PolyTerm](#letting-keepassrpc-accept-polyterm), then **Try Again** |
| The code was probably wrong | The code typed didn't match KeePass's | Type the code again from KeePass's window |
