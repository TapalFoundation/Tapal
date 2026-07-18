# Legacy Reference

The current TypeScript Apple Mail MCP server remains in `../apple-mail-mcp`
while the Avalonia/.NET client is built out.

Do not delete it yet. It contains the behavior we need to port:

- 27 MCP tools
- Apple Mail account/list/read/search/count/compose/manage behavior
- calendar invite extraction and iMIP responses
- triage and categorization rules
- benchmark and edge-case test coverage

Once the C# implementation reaches parity, this directory can become the final
landing place for archived legacy material.
