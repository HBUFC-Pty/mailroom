# Mailroom: rules for Claude

This repo is public, or about to be. Anyone can read every file, commit message, pull request and screenshot, and the history keeps them after a file is changed. Treat everything you commit or write on GitHub as published.

## Never commit, or write in a commit message or pull request

- **Real email addresses.** Use `example.com`, `club.example`, or `mailroom.test` (the only domain the IMAP checks accept).
- **Secrets:** passwords, tokens, API keys, client secrets, or the files that hold them (`google-client.json`, `google.tokens`, `imap.logins`, `msal.cache`, `.env`).
- **Real mail:** its text, subjects, senders, or screenshots of it. Screenshots and test output come from `--demo` only.
- **Real servers:** host names, IP addresses, ban limits or other settings. The `ssh dev` alias in the README is the one exception.
- **People and business:** names, clients, anything from Claude's memory or from other repos.
- **Paths with a Windows user name** (`C:\Users\<name>\...`). Use `%LOCALAPPDATA%` and the like.
- **Code from other projects** whose licence does not allow it. Wino Mail is GPL-3.0: take ideas from it, never code.

## Private notes

Write them in `private/`, or in a file named `*.private.*` or `*.local.*`. Git ignores all three, so they never leave this PC. Never `git add -f` one.

## Before every commit

1. `git config user.email` must end in `users.noreply.github.com`, so no work address goes into the history.
2. Read the staged diff, then run this. It lists email and IP addresses in the lines being added, other than the made-up ones; it should print nothing:

```powershell
git diff --cached -U0 | Where-Object { $_.StartsWith('+') } | Select-String '[\w.+-]+@[\w-]+(\.[\w-]+)+|\b(\d{1,3}\.){3}\d{1,3}\b' -AllMatches | ForEach-Object { $_.Matches.Value } | Where-Object { $_ -notmatch '@([\w-]+\.)*(example(\.com|\.org)?|mailroom\.test|users\.noreply\.github\.com|anthropic\.com)$|^127\.0\.0\.1$|^1\.0\.0\.0$' }
```
