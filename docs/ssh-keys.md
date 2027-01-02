# SSH keys

How PolyTerm signs in to an SSH server, and which keys it uses.

## What it tries

| The connection has | PolyTerm uses |
|---|---|
| A key file, a password or a vault entry (including a Bitwarden SSH Key item) | Only those |
| None of them | Your SSH agent's keys, then the default key files |

Jump hosts work the same way, each with what's set on its own connection. If the server doesn't take any of your keys,
PolyTerm asks for a login. It can't ask for a jump host, so set a login on that connection instead.

## The SSH agent

| System | Agent used |
|---|---|
| Linux, macOS | The one in `SSH_AUTH_SOCK` |
| Windows | A named pipe in `SSH_AUTH_SOCK` (`\\.\pipe\...`) if set; otherwise the **OpenSSH Authentication Agent** service (Windows has it turned off by default) |

- **Private keys stay in the agent.** PolyTerm only asks it to sign.
- **An agent that asks you to confirm** each use asks at least twice, since the terminal and the file sidebar connect
  separately. If you refuse, PolyTerm tries the next key.
- **Certificates** loaded in the agent work.
- Pageant isn't supported, and neither is `IdentityAgent` or anything else in `~/.ssh/config`.

## Default key files

`id_ed25519`, `id_ecdsa` and `id_rsa` in `~/.ssh`, in that order. One that needs a passphrase is left until last: if the
server doesn't take your other keys, PolyTerm [asks for its passphrase](#keys-with-a-passphrase).

## Setting a key file on a connection

**Private Key Path**, on the connection's **Advanced** tab. A leading `~` means your home folder.

- **If the key needs a passphrase,** see [below](#keys-with-a-passphrase).
- **If the file doesn't exist,** PolyTerm says so, unless the connection also has a password. Then it uses the
  password and notes the missing file in the log.

Set a key file if you have many keys. Most servers hang up after six keys they don't know, which can be before
PolyTerm gets to the right one.

## Keys with a passphrase

PolyTerm looks for the passphrase, or the unlocked key, in this order:

1. **The connection's login,** for a key file set on the connection. If the saved password unlocks the key, PolyTerm uses
   it for that and never sends it to the server.
2. **Your SSH agent,** if it holds the same key.
3. **You.** PolyTerm asks when you open the connection. It asks for a jump host's key too, and says which jump host.

What you type unlocks the key for that connection and is then forgotten. PolyTerm never saves it or sends it to the
server, so if the connection drops, open it again. **Skip This Key** goes on without the key, and may lead to the login
dialog.

To avoid typing it each time:

- **Load the key in your SSH agent.** This is the only way for a default key file, unless you set that file on the
  connection.
- **Or keep the passphrase in your password manager.** Set the key file on the connection, and choose the entry with the
  passphrase as its login. Without the key file, PolyTerm would take it for the account's password.

**A server that wants a key and a password:** save the password as the connection's login, and let the agent hold the
key or type its passphrase. If the passphrase is what's saved, PolyTerm asks for the password each time. Ticking
**Save this login to the connection** there would replace the passphrase.

## AI agents

An AI agent that opens a connection with no login set signs in with your keys in the same way. It never sees the keys,
and your approval policy decides whether it may open the connection. PolyTerm doesn't ask for a passphrase then: the
agent is told which key needs one.
