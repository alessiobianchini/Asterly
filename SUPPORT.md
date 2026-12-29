# Getting help

Asterly is an open source project maintained on a best-effort basis. There is no paid support and no response-time
promise.

## Before you ask

1. Read the [quick start](docs/quick-start.md) and [troubleshooting](docs/troubleshooting.md). They cover the errors
   people hit most often, such as a failed sign-in or a model call that does not answer.
2. Check the [documentation index](docs/README.md) for the page that matches your question.
3. Search the [open and closed issues](https://github.com/alessiobianchini/Asterly/issues?q=is%3Aissue).

## Ask a question or report a bug

- **Bug:** open an issue with the [bug report form](https://github.com/alessiobianchini/Asterly/issues/new?template=bug_report.yml).
  Attach a support bundle: **Settings > Diagnostics > Download support bundle**. It holds the version, the doctor
  report and redacted log tails. It leaves out the database, keys and chat messages, and it masks
  known secret formats. Issues are public and logs can still name hosts, folders or rooms, so open the zip and check it
  before you attach it.
- **Idea:** open an issue with the [feature request form](https://github.com/alessiobianchini/Asterly/issues/new?template=feature_request.yml).
- **Security problem:** do not use a public issue. Follow [SECURITY.md](SECURITY.md).

## What we cannot help with

- Running Asterly for several people or behind single sign-on. Asterly supports one trusted local user per install.
- Problems inside your LLM provider, MCP server or other third-party service.
