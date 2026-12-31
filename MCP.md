# dnSpy MCP server

dnSpy has a built-in [Model Context Protocol](https://modelcontextprotocol.io) server, so an AI assistant such as Claude can use dnSpy directly instead of clicking through its UI. It can:

- decompile and browse assemblies,
- debug .NET processes, especially Ferrite (Rust) servers: attach or start them, break, step, read the stack and locals, evaluate expressions and set breakpoints,
- inspect and control the Oxide plugins of a running Ferrite server live, without pausing it: read and change values, lock them, search them, set breakpoints on plugin methods and edit plugin code (Oxide recompiles and reloads it).

## Turning it on

The server starts with dnSpy. It's set in **Options > Debugger > MCP server**:

- **Enable on http://127.0.0.1:&lt;port&gt;/mcp**, on by default
- **Port**, 48711 by default. If you run several dnSpy instances, give each its own port (a second dnSpy can't use a port that's in use).

It listens on 127.0.0.1 only and has no authentication: any program on this PC can use it. Turn it off if that's a concern.

## Connecting a client

The transport is MCP "Streamable HTTP" (JSON-RPC over HTTP POST, JSON responses, no server-sent events). Endpoint: `http://127.0.0.1:48711/mcp`.

**Claude Code:**

```
claude mcp add --transport http dnspy http://127.0.0.1:48711/mcp
```

**Clients configured with JSON** (Claude Desktop with an HTTP bridge, Cursor, VS Code, ...):

```json
{
  "mcpServers": {
    "dnspy": { "type": "http", "url": "http://127.0.0.1:48711/mcp" }
  }
}
```

dnSpy must be running before the client connects. Every tool returns text (mostly JSON); errors come back as tool errors with a message saying what to do.

## Tools

### General

| Tool | Arguments | What it does |
|---|---|---|
| `status` | | dnSpy version, debugged processes and their state, where it's paused, the Ferrite agent's state, breakpoint count. Start here. |

### Decompiler (Assembly Explorer)

| Tool | Arguments | What it does |
|---|---|---|
| `list_assemblies` | `filter?` | Assemblies open in the Assembly Explorer |
| `open_assembly` | `path` | Opens a .dll/.exe in the Assembly Explorer |
| `find_types` | `query`, `assembly?`, `max?` | Types whose full name contains `query` |
| `type_members` | `type`, `assembly?` | Fields, properties, events, methods (with tokens), nested types |
| `decompile` | `type`, `member?`, `assembly?`, `language?` | C# (or `IL`, `Visual Basic`, ...) of a type, or of all members with a name |

Types are full names, eg. `BasePlayer`, `Ferrite.Host.EngineHost`, `Oxide.Plugins.TugMe`; nested types use `/` (`Outer/Inner`). For a Ferrite server, open what you need from `<install>\bin\` (eg. `Assembly-CSharp.dll`, `Ferrite.Host.dll`).

### Debugger

| Tool | Arguments | What it does |
|---|---|---|
| `list_processes` | | Running Ferrite servers that can be debugged |
| `attach` | `pid` | Attaches to a CoreCLR process. Its code is already JIT-optimized, so some locals show as unavailable. |
| `start_ferrite` | `executable`, `arguments?`, `workingDirectory?`, `noCrashReports?` (true), `noConsole?` (true) | Starts a server under the debugger with JIT optimizations off (all locals visible). `--no-crash-reports` is needed under a debugger; `-noconsole` avoids a Rust console crash at start-up. |
| `detach` | | Detaches; the process keeps running |
| `terminate` | | Ends the debugged processes |
| `break` | | Pauses everything and returns where |
| `continue` | | Resumes |
| `wait_for_pause` | `timeoutMs?` (30000) | Waits for a breakpoint, exception or step to pause the process; returns the location and recent output |
| `step` | `kind` (into, over, out), `threadId?` | Steps and waits |
| `skip_rest_of_method` | `threadId?` | Returns from the current `void` method without running the rest, eg. to skip `Environment.FailFast()`/`Exit()` |
| `threads` | `processId?` | Threads |
| `set_current_thread` | `threadId` | Thread used by stack/locals/evaluate/step |
| `stack` | `threadId?`, `max?` | Call stack (frame text, module, method, token, IL offset) |
| `locals` | `frame?`, `threadId?` | Parameters and locals of a frame, with values and types |
| `evaluate` | `expression`, `frame?`, `threadId?` | Evaluates a C# expression (method calls allowed), eg. `player.displayName`, `BasePlayer.activePlayerList.Count` |
| `assign` | `expression`, `value`, `frame?`, `threadId?` | Assigns, eg. `expression=this.config.Enabled`, `value=false` |
| `modules` | `filter?`, `processId?` | Loaded modules, in-memory ones included (Oxide plugins), with MVIDs |
| `debug_output` | `max?` | Program output, exceptions, breakpoint hits, process events, Ferrite pause messages |
| `add_breakpoint` | `module`, `type`, `method`, `overload?`, `ilOffset?`, `condition?` | Breakpoint in a loaded module, eg. `module=Assembly-CSharp.dll type=BasePlayer method=OnAttacked` |
| `list_breakpoints` | | Breakpoints with ids |
| `remove_breakpoint` | `id` (-1 = all) | Removes breakpoints |
| `enable_breakpoint` | `id`, `enabled` | Enables or disables one |

`stack`, `locals`, `evaluate` and `assign` need the process to be paused (`break`, or a breakpoint and `wait_for_pause`).

### Oxide plugins (live)

These use a small agent that dnSpy loads into the server the first time they're used. On Oxide servers dnSpy writes a temporary `oxide/plugins/DnSpyAgentLoader.cs`, Oxide loads it, and dnSpy deletes it again. Non-Oxide servers must have been started by dnSpy. The agent runs everything on the game's main thread, so values are consistent, but it can't answer while the debugger has the server paused: continue it first.

Harmony mods (DLLs in the server's `HarmonyMods` folder) are listed with the plugins and work with these tools by name: `plugin_methods`, `plugin_breakpoint`, `plugin_reload` (reloads the DLL), and `plugin_source_get` (decompiled, as they have no source).

| Tool | Arguments | What it does |
|---|---|---|
| `plugins_list` | `includeCore?` | Loaded plugins and Harmony mods (`"kind": "harmony"`): name, version, author, source file, type, in-memory module name (eg. `vyx1tsnj.nia.dll`) and MVID of the newest compiled version |
| `plugin_values` | `path`, `props?` (true), `max?` (200) | Members/items/entries of a value, with values, types, whether they're editable and locked |
| `plugin_get` | `path` | One value |
| `plugin_set` | `path`, `value` | Writes a field, property, list item or dictionary value: numbers, bools, strings, enums, vectors like `(1, 2, 3)` |
| `plugin_lock` | `path`, `value?` | Keeps a value: it's written back every frame if the game changes it (follows the path, so it applies again after a reload) |
| `plugin_unlock` | `path` | Removes a lock |
| `plugin_locks` | | Locks and their last error |
| `plugin_search` | `text`, `root?`, `depth?` (4), `max?` (200) | Finds names and values containing `text`, breadth first, in all plugins or under `root` |
| `plugin_methods` | `plugin` | Methods of the plugin and its nested types, with signatures and tokens |
| `plugin_breakpoint` | `plugin`, `method`, `enable?` (true) | Breakpoint at the start of a plugin method (name or exact signature from `plugin_methods`). It moves to the new code automatically when Oxide reloads the plugin. |
| `plugin_source_get` | `plugin`, `method?`, `language?` | The plugin's C# source file, or one method of it. Plugins without a .cs file (core plugins from Oxide extension DLLs) return code decompiled from the loaded module instead (`"decompiled": true`, read-only). |
| `plugin_source_set` | `plugin`, `method?`, `code`, `waitForReload?` (true) | Replaces a method (its whole declaration, attributes included) or the whole file, checks the syntax, saves, and waits until Oxide has recompiled and reloaded the plugin. This is how running plugin code is changed. |
| `plugin_reload` | `plugin` | Asks Oxide to reload a plugin |

#### Paths

Values are addressed by paths that are resolved again on every request, so they keep working after a plugin reload or when objects are replaced.

| Part | Meaning |
|---|---|
| `plugin:<name>` | A plugin instance (root) |
| `harmony:<name>` | A Harmony mod from the server's HarmonyMods folder (root). Its children are its classes (`/t:<type>`, each class's static members) and `/m:Hooks` (its IHarmonyModHooks instances). |
| `type:<full type name>` | Static members of a type (root), eg. `type:ConVar.Server` |
| `players` | `BasePlayer.activePlayerList` (root) |
| `entities` | `BaseNetworkable.serverEntities` (root) |
| `/m:<member>` | Field or property |
| `/i:<n>` | n-th item of a list, array or collection |
| `/k:<key>` | Dictionary value whose key's text is `<key>` |
| `/w:<member.path>=<value>` | First item (dictionary value) whose member path's text equals `<value>` |
| `/s:` | Static members of the current value's type |

Arguments after the colon are URI-escaped (`%2F` for `/`). Paths returned by `plugin_values` and `plugin_search` can be passed back as they are.

`w:` is the way to follow one object no matter where it is: `players/w:userID=76561198000000000` is that player even after they reconnect and get a new `BasePlayer` instance; `plugin:MyPlugin/m:data/w:userID=7656...` finds their data entry. Member paths can be nested: `w:net.ID.Value=12345`.

## Obfuscated names

Names made of invisible or unprintable characters, eg. `\u200D\u202C\u202E...` from an obfuscator, are shown as readable generated names such as `Zekomiravu`, everywhere in dnSpy (decompiler, Assembly Explorer, call stack, locals, Plugins window) and in every tool result. The same name always gives the same readable name, in every view and session. Tools accept the readable names as input: paths (`plugin:X/m:Zekomiravu`), `type:` roots, type and member names in `find_types`, `type_members`, `decompile`, `add_breakpoint`, and method names in the plugin tools.

## Examples

Inspect a plugin and change a setting:

```
plugins_list
plugin_values   path=plugin:TugMe
plugin_values   path=plugin:TugMe/m:config
plugin_set      path=plugin:TugMe/m:config/m:TugboatTick value=4
plugin_lock     path=plugin:TugMe/m:AdminDebug value=true
```

Follow a player and keep their health full:

```
plugin_values   path=players
plugin_lock     path=players/w:userID=76561198000000000/m:_health value=100
```

Break in a hook and look around:

```
plugin_methods     plugin=NZ8K
plugin_breakpoint  plugin=NZ8K method=OnTick
wait_for_pause
stack
locals
evaluate           expression=this.Name + " " + this.Version
plugin_breakpoint  plugin=NZ8K method=OnTick enable=false
continue
```

Change a plugin's code while the server runs:

```
plugin_source_get  plugin=TugMe method=tughelp
plugin_source_set  plugin=TugMe method=tughelp code="<the whole edited method>"
```

Debug a server from its start (all locals visible):

```
start_ferrite      executable=H:\Fserver\RustDedicated.exe arguments="+server.identity CustomMap ..."
wait_for_pause     timeoutMs=120000
```

## Notes

- Plugin tools fail with "The server is paused in the debugger" while it's paused; debugger tools that read the stack need it paused. Use `continue`/`break` accordingly.
- When dnSpy attaches to a running server, its code is already optimized: locals may show as "not available" and the `locals` tool returns those as errors. `start_ferrite` avoids this.
- Oxide plugin assemblies are in-memory modules with random names (`8 letters.3 letters`, eg. `vyx1tsnj.nia`). All plugins loaded at start-up can share one; a plugin reloaded later gets its own. The plugin tools always use the newest one.
- The same features are in dnSpy's UI: **Debug > Windows > Plugins (Ferrite/Oxide)**.
- With **Options > Debugger > Ferrite > Hide time spent paused from the game** on, dnSpy shifts the server's clocks after a pause and relaxes packet flood kicks while the network backlog drains, so connected clients aren't kicked after a long breakpoint.
