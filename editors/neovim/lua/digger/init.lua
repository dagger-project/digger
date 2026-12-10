local M = {}

local is_windows = vim.fn.has("win32") == 1 or vim.fn.has("win64") == 1

---@class DiggerSetupOptions
---@field path? string Path to the digger executable
---@field adapter_name? string DAP adapter name (default: "digger")
---@field commands? boolean Register :Digger* user commands (default: true)
---@field default_configurations? boolean Register default dap.configurations.cs (default: true)
---@field console? "internalConsole"|"integratedTerminal"|"externalTerminal" Default console mode
---@field just_my_code? boolean Default justMyCode setting (default: true)
---@field extra_args? string[] Extra arguments passed to `digger dap`

---@param configured? string
---@return string
function M.find_digger(configured)
  if configured and configured ~= "" then
    return configured
  end

  local env_path = vim.env.DIGGER_PATH
  if env_path and env_path ~= "" and vim.fn.executable(env_path) == 1 then
    return env_path
  end

  if vim.fn.executable("digger") == 1 then
    return "digger"
  end

  local home = vim.uv.os_homedir()
  if home then
    local exe = is_windows and "digger.exe" or "digger"
    local tool = home .. "/.dotnet/tools/" .. exe
    if vim.fn.executable(tool) == 1 then
      return tool
    end
  end

  return "digger"
end

---@param start_dir string
---@return string|nil
local function find_nearest_project(start_dir)
  local found = vim.fs.find(function(name)
    return name:match("%.csproj$") ~= nil or name:match("%.fsproj$") ~= nil
  end, { path = start_dir, upward = true, type = "file" })
  return found[1]
end

---@param root string
---@return string[]
local function find_workspace_projects(root)
  local projects = vim.fs.find(function(name)
    return name:match("%.csproj$") ~= nil or name:match("%.fsproj$") ~= nil
  end, { path = root, upward = false, limit = 50, type = "file" })

  table.sort(projects)
  return projects
end

---@param cb fun(project: string|nil)
local function pick_project(cb)
  local buf_dir = vim.fn.expand("%:p:h")
  local cwd = vim.fn.getcwd()
  local projects = find_workspace_projects(cwd)

  if #projects == 0 then
    local nearest = buf_dir ~= "" and find_nearest_project(buf_dir) or nil
    if nearest then
      cb(nearest)
      return
    end
    vim.ui.input({ prompt = "Path to .csproj: ", default = cwd .. "/", completion = "file" }, function(input)
      cb(input and input ~= "" and input or nil)
    end)
    return
  end

  if #projects == 1 then
    cb(projects[1])
    return
  end

  local nearest = buf_dir ~= "" and find_nearest_project(buf_dir) or nil
  if nearest then
    for i, p in ipairs(projects) do
      if p == nearest then
        table.remove(projects, i)
        table.insert(projects, 1, p)
        break
      end
    end
  end

  vim.ui.select(projects, {
    prompt = "Select .NET project:",
    format_item = function(item)
      local rel = vim.fn.fnamemodify(item, ":.")
      if item == nearest then
        return rel .. " (current)"
      end
      return rel
    end,
  }, function(choice)
    cb(choice)
  end)
end

---@param project_path string
---@return string[]
local function read_launch_profiles(project_path)
  local dir = vim.fn.fnamemodify(project_path, ":h")
  local file = dir .. "/Properties/launchSettings.json"
  if vim.fn.filereadable(file) ~= 1 then
    return {}
  end

  local lines = vim.fn.readfile(file)
  local ok, decoded = pcall(vim.json.decode, table.concat(lines, "\n"))
  if not ok or type(decoded) ~= "table" or type(decoded.profiles) ~= "table" then
    return {}
  end

  local names = {}
  for name, profile in pairs(decoded.profiles) do
    if type(profile) == "table" and (profile.commandName == nil or profile.commandName == "Project") then
      table.insert(names, name)
    end
  end
  table.sort(names)
  return names
end

---Picks a running .NET process using `digger ps --json`.
---@param digger_bin string
---@param cb fun(pid: integer|nil)
function M.pick_dotnet_process(digger_bin, cb)
  vim.system({ digger_bin, "ps", "--json" }, { text = true }, function(res)
    vim.schedule(function()
      if res.code ~= 0 then
        vim.notify("digger ps failed: " .. (res.stderr or ""), vim.log.levels.ERROR)
        cb(nil)
        return
      end

      local ok, processes = pcall(vim.json.decode, res.stdout or "[]")
      if not ok or type(processes) ~= "table" or #processes == 0 then
        vim.notify("No running .NET processes found.", vim.log.levels.WARN)
        cb(nil)
        return
      end

      vim.ui.select(processes, {
        prompt = "Attach to .NET process:",
        format_item = function(item)
          return string.format("%6d  %s (%s)", item.pid, item.name, item.runtime or "")
        end,
      }, function(choice)
        cb(choice and choice.pid or nil)
      end)
    end)
  end)
end

---Shows in-flight async tasks via Digger's `digger/tasks` DAP request.
---@param all? boolean Include framework async tasks
function M.show_tasks(all)
  local dap = require("dap")
  local session = dap.session()
  if not session then
    vim.notify("No active DAP session.", vim.log.levels.WARN)
    return
  end

  session:request("digger/tasks", { all = all == true }, function(err, body)
    vim.schedule(function()
      if err then
        vim.notify("digger/tasks failed: " .. (err.message or tostring(err)), vim.log.levels.ERROR)
        return
      end

      local tasks = body and body.tasks or {}
      if #tasks == 0 then
        vim.notify("No async tasks in flight.", vim.log.levels.INFO)
        return
      end

      vim.ui.select(tasks, {
        prompt = "Async tasks in flight:",
        format_item = function(t)
          local loc = t.sourcePath and (vim.fn.fnamemodify(t.sourcePath, ":t") .. ":" .. tostring(t.line)) or ""
          local state = t.isRunning and (t.threadId ~= 0 and ("running on #" .. t.threadId) or "running") or "awaiting"
          local caller = t.awaitedBy and (" <- " .. t.awaitedBy) or ""
          return string.format("Task %d  %s %s [%s]%s", t.id, t.name, loc, state, caller)
        end,
      }, function(choice)
        if not choice then
          return
        end

        if choice.sourcePath and choice.line and choice.line > 0 then
          vim.cmd.edit(vim.fn.fnameescape(choice.sourcePath))
          pcall(vim.api.nvim_win_set_cursor, 0, { choice.line, 0 })
        end

        session:request("stackTrace", { threadId = choice.virtualThreadId, startFrame = 0, levels = 25 }, function(st_err, st_body)
          if st_err or not st_body or not st_body.stackFrames then
            return
          end
          vim.schedule(function()
            local lines = { string.format("Async Task %d: %s", choice.id, choice.name) }
            for i, frame in ipairs(st_body.stackFrames) do
              local src = frame.source and frame.source.path and (vim.fn.fnamemodify(frame.source.path, ":.") .. ":" .. tostring(frame.line)) or ""
              table.insert(lines, string.format("  %d. %s %s", i, frame.name, src))
            end
            vim.notify(table.concat(lines, "\n"), vim.log.levels.INFO, { title = "Digger Async Stack" })
          end)
        end)
      end)
    end)
  end)
end

---Sets the next statement (`gotoTargets` + `goto`) to the current cursor line.
function M.goto_cursor()
  local dap = require("dap")
  local session = dap.session()
  if not session then
    vim.notify("No active DAP session.", vim.log.levels.WARN)
    return
  end

  local thread_id = session.stopped_thread_id
  if not thread_id then
    vim.notify("Debuggee must be paused to set next statement.", vim.log.levels.WARN)
    return
  end

  local path = vim.api.nvim_buf_get_name(0)
  local line = vim.api.nvim_win_get_cursor(0)[1]
  session:request("gotoTargets", { source = { path = path }, line = line }, function(err, body)
    vim.schedule(function()
      if err then
        vim.notify("gotoTargets failed: " .. (err.message or tostring(err)), vim.log.levels.ERROR)
        return
      end

      local targets = body and body.targets or {}
      if #targets == 0 then
        vim.notify("Cannot set next statement to line " .. line .. " (must be inside the current method).", vim.log.levels.WARN)
        return
      end

      session:request("goto", { threadId = thread_id, targetId = targets[1].id }, function(goto_err)
        if goto_err then
          vim.schedule(function()
            vim.notify("goto failed: " .. (goto_err.message or tostring(goto_err)), vim.log.levels.ERROR)
          end)
        end
      end)
    end)
  end)
end

---Picks a call target on the current statement (`stepInTargets`) and steps into it.
function M.step_in_target()
  local dap = require("dap")
  local session = dap.session()
  if not session or not session.current_frame then
    vim.notify("No stopped frame in active DAP session.", vim.log.levels.WARN)
    return
  end

  local frame_id = session.current_frame.id
  local thread_id = session.stopped_thread_id
  session:request("stepInTargets", { frameId = frame_id }, function(err, body)
    vim.schedule(function()
      if err then
        vim.notify("stepInTargets failed: " .. (err.message or tostring(err)), vim.log.levels.ERROR)
        return
      end

      local targets = body and body.targets or {}
      if #targets == 0 then
        dap.step_into()
        return
      end

      if #targets == 1 then
        session:request("stepIn", { threadId = thread_id, targetId = targets[1].id })
        return
      end

      vim.ui.select(targets, {
        prompt = "Step into target:",
        format_item = function(t)
          return t.label
        end,
      }, function(choice)
        if choice then
          session:request("stepIn", { threadId = thread_id, targetId = choice.id })
        end
      end)
    end)
  end)
end

---@param opts? DiggerSetupOptions
function M.setup(opts)
  opts = opts or {}
  local dap = require("dap")
  local adapter_name = opts.adapter_name or "digger"
  local digger_bin = M.find_digger(opts.path)
  local adapter_args = { "dap" }
  for _, arg in ipairs(opts.extra_args or {}) do
    table.insert(adapter_args, arg)
  end

  dap.adapters[adapter_name] = {
    type = "executable",
    command = digger_bin,
    args = adapter_args,
    options = {
      detached = not is_windows,
    },
  }

  local default_console = opts.console or "internalConsole"
  local default_jmc = opts.just_my_code ~= false

  if opts.default_configurations ~= false then
    local configs = {
      {
        type = adapter_name,
        name = "Digger: Launch project (auto-build)",
        request = "launch",
        console = default_console,
        justMyCode = default_jmc,
        project = function()
          return coroutine.create(function(coro)
            pick_project(function(choice)
              coroutine.resume(coro, choice or dap.ABORT)
            end)
          end)
        end,
      },
      {
        type = adapter_name,
        name = "Digger: Launch project (launchSettings.json profile)",
        request = "launch",
        console = default_console,
        justMyCode = default_jmc,
        project = function()
          return coroutine.create(function(coro)
            pick_project(function(choice)
              M._selected_project = choice
              coroutine.resume(coro, choice or dap.ABORT)
            end)
          end)
        end,
        launchProfile = function()
          return coroutine.create(function(coro)
            local proj = M._selected_project
            if not proj then
              coroutine.resume(coro, "*")
              return
            end
            local profiles = read_launch_profiles(proj)
            if #profiles == 0 then
              coroutine.resume(coro, nil)
              return
            end
            if #profiles == 1 then
              coroutine.resume(coro, profiles[1])
              return
            end
            vim.ui.select(profiles, { prompt = "Select launchSettings profile:" }, function(choice)
              coroutine.resume(coro, choice or dap.ABORT)
            end)
          end)
        end,
      },
      {
        type = adapter_name,
        name = "Digger: Debug tests (project)",
        request = "launch",
        console = default_console,
        justMyCode = default_jmc,
        project = function()
          return coroutine.create(function(coro)
            pick_project(function(choice)
              coroutine.resume(coro, choice or dap.ABORT)
            end)
          end)
        end,
        testFilter = function()
          local filter = vim.fn.input("Test filter (empty for all): ")
          return filter ~= "" and filter or nil
        end,
      },
      {
        type = adapter_name,
        name = "Digger: Launch .dll / executable",
        request = "launch",
        console = default_console,
        justMyCode = default_jmc,
        program = function()
          return vim.fn.input("Path to dll/exe: ", vim.fn.getcwd() .. "/bin/Debug/", "file")
        end,
      },
      {
        type = adapter_name,
        name = "Digger: Attach to .NET process",
        request = "attach",
        justMyCode = default_jmc,
        processId = function()
          return coroutine.create(function(coro)
            M.pick_dotnet_process(digger_bin, function(pid)
              coroutine.resume(coro, pid or dap.ABORT)
            end)
          end)
        end,
      },
    }

    dap.configurations.cs = configs
    dap.configurations.fsharp = configs
  end

  if opts.commands ~= false then
    vim.api.nvim_create_user_command("DiggerTasks", function(cmd)
      M.show_tasks(cmd.bang or cmd.args == "all" or cmd.args == "-a")
    end, { bang = true, nargs = "?", desc = "Inspect in-flight .NET async tasks" })

    vim.api.nvim_create_user_command("DiggerGoto", function()
      M.goto_cursor()
    end, { desc = "Set next statement to the current line" })

    vim.api.nvim_create_user_command("DiggerStepInTarget", function()
      M.step_in_target()
    end, { desc = "Pick a call on the current statement to step into" })

    vim.api.nvim_create_user_command("DiggerAttach", function()
      M.pick_dotnet_process(digger_bin, function(pid)
        if pid then
          dap.run({ type = adapter_name, name = "Digger: Attach", request = "attach", processId = pid, justMyCode = default_jmc })
        end
      end)
    end, { desc = "Pick a running .NET process and attach" })
  end
end

return M
