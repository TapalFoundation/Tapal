# Legacy Reference

The former TypeScript Apple Mail MCP repository is retained in the private
workspace archive while the Avalonia/.NET client reaches migration parity. It
is not nested in, built by, or distributed with this public repository.

Do not delete it yet. It contains the behavior we need to port:

- 27 MCP tools
- Apple Mail account/list/read/search/count/compose/manage behavior
- calendar invite extraction and iMIP responses
- triage and categorization rules
- benchmark and edge-case test coverage

Once the C# implementation reaches parity, maintainers can retire that private
recovery source under the workspace retention policy.
