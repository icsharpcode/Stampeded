# Stampeded!

**Never re-read a pull request because of a force-push.**

You review a pull request. The author rebases, amends and force-pushes. GitHub can compare the two
pushes, but it mixes the author's edits with everything the rebase brought in. Stampeded! remembers
what you read, puts that onto the new base, and shows you what the author changed since.

![Since your last pass: three of eight files, and only the author's own edits in them](docs/tour/images/05-03-since-last-pass.png)

Stampeded! is a keyboard-driven desktop app for reviewing pull requests on GitHub, Azure DevOps and
Bitbucket Data Center, and local branches before they become one. It runs on Windows, macOS and
Linux.

- See the re-review at work: [Come back after a force push](docs/tour/05-after-a-force-push.md)
- All [feature tours](docs/tour/README.md): eight short walks with screenshots, most of which you
  can follow in a demo repository
- Siegi and Chris recorded a brief [Introduction to Stampeded!](https://youtu.be/r16YIcvLlg4)

## What survives a force-push

- **Your place.** A file that still reads the way you read it stays ticked off. One that changed is
  marked `new!`.
- **The diff that matters.** **Since Last Pass** leaves out what the rebase brought in from the
  target branch, even though it is part of the difference between the two pushes. You choose what
  counts as your last pass: the last file you ticked off, your last submitted review, or the last
  time you opened it.
- **The comments.** When the line a comment was written on has moved, it is found again by its
  content, and failing that by the member it was written in.

There is a limit: where the new base touched the same lines you had read, the two cannot always be
told apart, and that file can show more than the author's edits. The review says so when it happens.

## Work the change out yourself

Stampeded! does not summarise a change or judge it for you. It gives you what you need to
understand it:

- **Code navigation on both sides of the diff.** Go to definition, find references, hover docs and
  call graphs work in the new code and in the code the change deletes. A C# type from a package
  opens decompiled.
- **Tests and coverage of the head**, for .NET, without touching your checkout. Added lines no test
  ran are marked in the diff, and a run against the base tells you which failures are new.
- **The whole change or one commit at a time**, with blame and file history at hand and the rest of
  the codebase one key away.
- **A merge queue without a server.** It lives in a git ref on the remote, shared by everyone who
  reviews the repository with this tool.
- **Reading offline.** A pull request you opened once opens again without a network.

### Languages

| Language | Code navigation | Needs |
| --- | --- | --- |
| C# | yes, and decompiled definitions | the .NET SDK |
| Python | yes | Python; a language server is installed for you if there is none |
| C and C++ | yes | `clangd` on the `PATH`, and a `compile_commands.json` for good answers |

Every other language still gets the diff, syntax colours, comments and everything about
force-pushes.

## Get started

You need `git`, the [.NET 10 SDK](https://dotnet.microsoft.com/download), and for GitHub the
[`gh`](https://cli.github.com/) CLI logged in with `gh auth login`.

    git clone https://github.com/icsharpcode/Stampeded
    cd Stampeded
    dotnet run --project src/Stampeded

Then **Review > Open from URL...** and enter a repository or a pull request.

The other hosts need something else in place of `gh`:

- **Azure DevOps:** the `az` CLI with its `azure-devops` extension, logged in with `az login`.
- **Bitbucket Data Center:** `curl`, with your access in `.netrc`. For an SSH remote, name the
  server once: `git config stampeded.bitbucketBaseUrl https://bitbucket.example.com`.

Stampeded! has no account and no token of its own. It asks the command line tools you are already
logged in with, so it sees what you may see and nothing else.

## Why we built it

gitk, Fork and similar tools are great for managing history and branches, but they show commits and
a diff with little context, and you cannot navigate in it. Pull requests on GitHub have the same
gap: no context, no tooltips, none of what an IDE gives you. And we force-push a lot in
[ILSpy](https://github.com/icsharpcode/ILSpy), which is where re-reading the same code got old.

**Why CLI tools instead of API calls?** There is no OAuth application to register, and the tool
always works with the user's own permissions. It also makes `git mergetool` available as it is, so
there was no need to build a merge tool.

**Why no infinite scroll?** `v` marks the file as viewed and opens the next one.

**Why the name?** At times, it felt like a stampede of pull requests thundering towards the code
reviewer for merging, thus the tagline "The PRs stampeded to the merge queue". The exclamation mark
is a nod to our C# roots, specifically the damnit operator.

## Working on Stampeded!

The [developer documentation](docs/README.md) describes how it is built.

Built with Avalonia and AvaloniaEdit. Editor components are adapted from
[ILSpy](https://github.com/icsharpcode/ILSpy) (MIT); the diff view takes ideas from
[Aehnlich](https://github.com/Dirkster99/Aehnlich) (MIT).
