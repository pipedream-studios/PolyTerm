# PowerShell on Windows hosts, over SSH or WinRM

PolyTerm has no WinRM connection type. There are two ways to get a remote PowerShell in a tab:

| Way | When to use it |
| --- | --- |
| [SSH](#over-ssh) | Whenever you can turn SSH on at the host. You also get file transfer and credentials from your vault |
| [WinRM, in a Local Shell tab](#over-winrm) | The host has WinRM (PowerShell remoting) and SSH can't be turned on |

## Over SSH

1. On the host, turn on OpenSSH Server. Windows Server 2025 has it installed but turned off. On older versions it's an
   optional feature. See Microsoft's
   [Get started with OpenSSH](https://learn.microsoft.com/windows-server/administration/openssh/openssh_install_firstuse).
2. To start in PowerShell rather than `cmd`, set `DefaultShell` as in Microsoft's
   [OpenSSH Server configuration](https://learn.microsoft.com/windows-server/administration/openssh/openssh-server-configuration).
3. In PolyTerm, add an ordinary SSH connection.

## Over WinRM

PowerShell itself makes the connection, inside a **Local Shell** tab. The host needs PowerShell remoting turned on, and
your user must be allowed to use it (an administrator, or a member of Remote Management Users).

PolyTerm's vault isn't used: PowerShell asks for the password each time. Don't put a password in the arguments, as
they're saved as plain text.

Saving this as a connection needs a PolyTerm release after 1.7.0. In 1.7.0 on Windows, choose
**File → New Connection → Local Shell** and type the `Enter-PSSession` command instead.

### From Windows

Add a connection, choose **Local Shell** as its protocol, then **Remote PowerShell (WinRM)** under **Start From**. In the
arguments, replace `your-server` and `your-user` with your own:

```text
-NoExit -Command "Enter-PSSession -ComputerName your-server -Credential your-user"
```

Windows asks for the password in its own window. `exit` goes back to a PowerShell on your own computer.

### From macOS and Linux

The remoting built into PowerShell doesn't work here ("no supported WSMan client library was found"). The
[PSWSMan](https://github.com/jborean93/PSWSMan) module adds its own. It's made by a third party, not by Microsoft or
PolyTerm. In PolyTerm 1.7.0 and earlier, PowerShell hangs in a tab on macOS and Linux.

1. In PowerShell 7.4 or newer, install the module:

   ```powershell
   Install-PSResource -Name PSWSMan -Scope CurrentUser
   ```

2. Add a connection, choose **Local Shell** as its protocol, then **Remote PowerShell (WinRM)** under **Start From**. In
   the arguments, replace `your-server` and `your-user` with your own:

   ```text
   -NoLogo -NoExit -Command 'Enter-WinRMSession -ComputerName your-server -Credential your-user -SessionOption (New-WinRMSessionOption -AuthProvider Devolutions)'
   ```

   If it isn't listed, PolyTerm didn't find PowerShell 7. Fill in the arguments yourself, with the path that `which pwsh`
   gives as the **Shell Executable**.

The password is asked for in the tab, and isn't shown as you type.

`-AuthProvider Devolutions` was needed to sign in to a computer that isn't on a domain. Without it, PSWSMan uses the
system's Kerberos setup.

### Use HTTPS where you can

Without a domain, sign-in uses NTLM. PSWSMan's documentation says to use that only over HTTPS, because its encryption
over plain HTTP is weak. If the host has an HTTPS listener, add `-UseSSL` to either command.

### If it doesn't connect

- **The tab stays blank for about 25 seconds, then shows an error (Windows):** nothing answered. Check that WinRM is on
  at the host, and that its firewall allows port 5985, or 5986 for HTTPS.
- **Anything else:** the message comes from PowerShell. See Microsoft's
  [about_Remote_Troubleshooting](https://learn.microsoft.com/powershell/module/microsoft.powershell.core/about/about_remote_troubleshooting).

## What has been tested

On 2026-12-30, against Windows 11 that isn't on a domain, over HTTP:

- **Windows:** Windows PowerShell 5.1, connecting to the same computer.
- **macOS:** the app on macOS, with PowerShell 7.6 and PSWSMan 3.1.0 in a Linux container, connecting to another computer.

HTTPS, domain (Kerberos) sign-in, and PSWSMan running directly on macOS haven't been tested.
