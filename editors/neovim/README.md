# Digger for Neovim (`nvim-dap`)

First-class `nvim-dap` integration for [Digger](../../README.md) on Windows, Linux, and macOS.

## Features

* Auto-discovers `digger` (`path` option, `$DIGGER_PATH`, `PATH`, or `~/.dotnet/tools/digger`).
* **Auto-build project launches** (`"project"` launch option — no hunting for `bin/Debug/net10.0/*.dll`).
* **`Properties/launchSettings.json` profile picker** (sets `ASPNETCORE_URLS`, `environmentVariables`, `commandLineArgs`, `workingDirectory`).
* **Test debugging** for both Microsoft.Testing.Platform and VSTest test projects.
* **Smart `.NET` attach picker** powered by `digger ps --json` (lists only running CoreCLR processes).
* **Async tasks inspector** (`:DiggerTasks` / `:DiggerTasks!`), **set next statement** (`:DiggerGoto`), and **step-in targets** (`:DiggerStepInTarget`).
* In `:DapToggleRepl`, you can also run `!tasks`, `!tasks -a`, and `!call <expr>`.

## Installation (`lazy.nvim`)

From a local checkout of this repository:

```lua
{
  dir = "C:/Users/you/Projects/CSharp/digger/editors/neovim", -- or ~/src/digger/editors/neovim
  dependencies = {
    "mfussenegger/nvim-dap",
    -- Optional UI & virtual text:
    "rcarriga/nvim-dap-ui",
    "nvim-neotest/nvim-nio",
    "theHamsta/nvim-dap-virtual-text",
  },
  config = function()
    require("digger").setup({
      -- path = "C:/path/to/digger.exe", -- optional override
      console = "internalConsole",       -- or "integratedTerminal" for stdin
      just_my_code = true,
    })
  end,
}
```

## Commands

| Command | Action |
| --- | --- |
| `:DiggerTasks` (`:DiggerTasks!`) | Pick an in-flight async task (`!` includes framework tasks) and inspect its logical call stack |
| `:DiggerStepInTarget` | Pick which call on the current line to step into (`stepInTargets`) |
| `:DiggerGoto` | Set next statement to the current cursor line (`gotoTargets` / `goto`) |
| `:DiggerAttach` | Pick a running `.NET` process (`digger ps --json`) and attach |

## Suggested Keymaps

```lua
local dap = require("dap")
vim.keymap.set("n", "<F5>", dap.continue, { desc = "Debug: Continue / Launch" })
vim.keymap.set("n", "<S-F5>", dap.terminate, { desc = "Debug: Terminate" })
vim.keymap.set("n", "<C-S-F5>", dap.restart, { desc = "Debug: Restart" })
vim.keymap.set("n", "<F9>", dap.toggle_breakpoint, { desc = "Debug: Toggle Breakpoint" })
vim.keymap.set("n", "<F10>", dap.step_over, { desc = "Debug: Step Over" })
vim.keymap.set("n", "<F11>", dap.step_into, { desc = "Debug: Step Into" })
vim.keymap.set("n", "<S-F11>", dap.step_out, { desc = "Debug: Step Out" })
vim.keymap.set("n", "<leader>dt", "<cmd>DiggerTasks<cr>", { desc = "Debug: Async Tasks" })
vim.keymap.set("n", "<leader>dg", "<cmd>DiggerGoto<cr>", { desc = "Debug: Set Next Statement" })
vim.keymap.set("n", "<leader>ds", "<cmd>DiggerStepInTarget<cr>", { desc = "Debug: Step Into Target" })
vim.keymap.set("n", "<leader>da", "<cmd>DiggerAttach<cr>", { desc = "Debug: Attach .NET Process" })
```
