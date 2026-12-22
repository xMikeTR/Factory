# claude-code: read XML-style tool calls, retry unreadable ones, honest stall advice

Date: 2026-12-22

## What changed

- `ClaudeCodeChatClient` reads `<invoke name="X"><parameter name="p">v</parameter></invoke>` (with or without a `function_calls` wrapper or a namespace prefix) when the reply has no JSON `tool_calls`. JSON keeps priority. The calls become ordinary `FunctionCallContent`, so they go through the same policy layer as JSON calls. The scanner is in `ClaudeCodeXmlCalls`.
- Values are taken exactly as written: no XML parser, no entity decoding, no trimming. A parameter the tool's schema types as `string` stays a raw string; other types are parsed as JSON (a typed value that does not parse makes the reply unreadable).
- Not run: a call that starts inside a ``` fence within other text (a quoted example; a reply that is only one fenced block of calls is unreadable instead, so it gets the corrective retry), a reply with anything but whitespace between or after the calls, a value that contains `<parameter`, `<invoke` or `</invoke>` text (where it ends is ambiguous), an unknown tool name, a repeated parameter. An invoke that is not closed before the text ends counts as cut off (`LooksCutOff`, the `claude_code.truncated` flag), never as a call. An identical repeated `declare_done` in one reply runs once.
- When tools were offered and the reply tried to call one but cannot be read (malformed JSON or XML, an unknown tool, calls in the middle of prose), the client sends one corrective retry: its own reply plus a short message restating the JSON form and the tool names. Usage is the sum of both calls. A plain prose reply, a quoted example and a cut-off reply do not retry.
- Ledger: `model_text` gains outcome `unreadable` (the first reply, payload `{chars, reply, truncated, retried, recovered}`); the usual `no_tool_calls` row follows when the retry also fails. No other row changed.
- `ToolRules` says to use only the JSON form, also for the finishing tool, never XML tags.
- A checkpoint for a unit that failed because a task stalled ("not making progress") now says the pipeline stalled, the design does not need to change, and to start again with a new run id (the same id does not retry an abandoned task). The message keeps its shape up to `Next:`, which designc strips; the `checkpoint` row's `next` field carries the same text. Row schemas are unchanged.

## Why

A claude-code implementer finished with XML tags for the last tool calls in three turns, so `declare_done` never counted, the configurator saw no change and abandoned the task although the code was right.
