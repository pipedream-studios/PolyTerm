# SSH keys

How PolyTerm signs in to an SSH server, and which keys it uses.

## What it tries

| The connection has | PolyTerm uses |
|---|---|
| A key file, a password or a vault entry | Only those |
| None of them | Your SSH agent's keys, then the default key files |

Jump hosts work the same way, each with what's set on its own connection. If the server doesn't take any of your keys,
PolyTerm asks for a login. It can't ask for a jump host, so set a login on that connection instead.

## The SSH agent

| System | Agent used |
|---|---|
| Linux, macOS | The one in `SSH_AUTH_SOCK` |
| Windows | The **OpenSSH Authentication Agent** service. Windows has it turned off by default |

- **Private keys stay in the agent.** PolyTerm only asks it to sign.
- **An agent that asks you to confirm** each use asks at least twice, since the terminal and the file sidebar connect
  separately. If you refuse, PolyTerm tries the next key.
- **Certificates** loaded in the agent work.
- Pageant isn't supported, and neither is `IdentityAgent` or anything else in `~/.ssh/config`.

## Default key files

`id_ed25519`, `id_ecdsa` and `id_rsa` in `~/.ssh`, in that order. One that needs a passphrase is left out: load it in
your agent, or set it on the connection. If PolyTerm can't sign in without it, it says which file it left out.

## Setting a key file on a connection

**Private Key Path**, on the connection's **Advanced** tab. A leading `~` means your home folder.

- **If the key needs a passphrase,** set it as the connection's password.
- **If the file doesn't exist,** PolyTerm says so, unless the connection also has a password. Then it uses the
  password and notes the missing file in the log.

Set a key file if you have many keys. Most servers hang up after six keys they don't know, which can be before
PolyTerm gets to the right one.

## AI agents

An AI agent that opens a connection with no login set signs in with your keys in the same way. It never sees the keys,
and your approval policy decides whether it may open the connection.
