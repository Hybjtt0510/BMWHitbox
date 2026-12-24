--[[
BMWHitbox / BMWNativeObserver  v0.851
  ------------------------------------------------------------------
  职责：
    1) hook 判定 Notify / 投射物生成，把事件写到 shape_bridge\events.tsv
    2) 全局倍速（QPC speedhack，菜单/败阵/过场/UI 都走同一时钟）
    3) 热键与菜单控制（速度、显示开关、棍势、基础攻击、血量、无敌、霸体、方向键功能）

  热键（v1.7.2 小键盘；NumLock 必须开）：
    Ctrl+Num1          Mod 总开关（默认关）：开=注册判定 hook，关=注销 hook 不再检测
    Num1               慢速预设切换；再按一次回原速（默认 0.1x，F9 可改）
    Num2               闪身判定框（蓝）开关（只隐藏/显示）
    Num3               攻击判定框（黄）开关（只隐藏/显示）
    Num4               快速预设切换；再按一次回原速（默认 10x，F9 可改）
    Num5               保持满棍势 开关（风灵“无限棍势”对应；C# 每 50ms 补满）
    Num6               一次性回到预设棍势（预设值由 F9 的“棍势 应用”保存）
    Num7               霸体（ImmueStiff 免疫硬直）开关
    Num8               真实无敌（ImmueDamage，免伤）开关
    ↑ / ↓ / ← / →      箭头开关：↑识破+退寸必成功 / ↓法术无冷却 / ←翻滚必闪身 / →定身必瞬击
    Ctrl+Num5          快速预设切换（向风灵看齐，与 Num4 同功能）
    Num+ / Num-        全局加速 / 减速（每次 x2 / ÷2）
    Num.               复原：倍速回 1.0x（必需键，任何时候都有效）
    Num/               恢复正常攻击力：让游戏自己重算攻击力（不恢复血量/棍势，不改倍速）
    Num*               将当前血量一次性设为 F9“当前血量”最近保存的目标值（不锁、不改HpMax）
    Ctrl+Num.          全部重置（速度 + 角色 custom 清 1.0）
F9                 呼出 C# 浮窗菜单（Esc 也可关闭；可手动输入棍势/攻击/速度，编辑 Num1/Ctrl+Num5 速度预设，切换满棍势/无敌/霸体）
    Ctrl+Num3          BPOD/身体框开关（不常用）
    Ctrl+Num/          暂停 / 恢复（不常用）

  注意：本机 UE4SS 3.x 的 Key.NUM_ZERO 被错误映射到 Numpad9（已知 bug），
       所以不使用 Num0，改用 Num1；Ctrl+Num0 也不再绑定。

  输出：
    %LOCALAPPDATA%\b1\shape_bridge\events.tsv
    %LOCALAPPDATA%\b1\shape_bridge\control.tsv
]]

local MOD = "BMWHitbox"
local BASE = (os.getenv("LOCALAPPDATA") or ((os.getenv("USERPROFILE") or ".") .. "/AppData/Local")) .. "/b1/shape_bridge"
local EVENTS = BASE .. "/events.tsv"
local CONTROL = BASE .. "/control.tsv"
local LUALOG = EVENTS .. ".lua.log"
local MENU_CMD = BASE .. "/menu_cmd.txt"
local PRESETS = BASE .. "/speed_presets.txt"
local COLLISION_DIAG = BASE .. "/collision_diag.log"
local MONTAGE_DIAG = BASE .. "/montage_diag.log"

os.execute('if not exist "' .. BASE:gsub("/", "\\") .. '" mkdir "' .. BASE:gsub("/", "\\") .. '" >nul 2>nul')

local function log(fmt, ...)
    local ok, msg = pcall(string.format, fmt, ...)
    if not ok then msg = tostring(fmt) end
    pcall(function()
        local f = io.open(LUALOG, "a")
        if f then f:write(os.date("%H:%M:%S") .. " " .. msg .. "\n"); f:close() end
    end)
end

local function write_event(line)
    pcall(function()
        local f = io.open(EVENTS, "a")
        if f then f:write(line .. "\n"); f:close() end
    end)
end

-- 新会话清空 events，避免 C# 重放旧事件
pcall(function()
    local f = io.open(EVENTS, "w")
    if f then f:write(""); f:close() end
end)

----------------------------------------------------------------------
-- 基础工具
----------------------------------------------------------------------
local function pget(obj, field)
    if obj == nil then return nil end
    local ok, v = pcall(function() return obj[field] end)
    if ok then return v end
    return nil
end

local function pcall_ret(fn, ...)
    local ok, v = pcall(fn, ...)
    if ok then return v end
    return nil
end

local function is_valid(obj)
    if obj == nil then return false end
    local ok, v = pcall(function() return obj:IsValid() end)
    return ok and v == true
end

local function objname(v)
    if v == nil then return "?" end
    local ok, n = pcall(function() return v:GetFullName() end)
    if ok and type(n) == "string" then return n end
    return "?"
end

local function addr_of(v)
    if v == nil then return "0" end
    local ok, a = pcall(function() return v:GetAddress() end)
    if ok and a ~= nil then return tostring(a) end
    return "0"
end

local function num_of(v)
    if v == nil then return nil end
    local n = tonumber(v)
    if n ~= nil then return n end
    local ok, x = pcall(function() return v:get() end)
    if ok then return tonumber(x) end
    return nil
end

local function iter_array(arr)
    local out = {}
    if arr == nil then return out end
    local ok = pcall(function()
        arr:ForEach(function(_i, elem)
            local v = elem
            local ok2, got = pcall(function() return elem:get() end)
            if ok2 and got ~= nil then v = got end
            out[#out + 1] = v
        end)
    end)
    if ok and #out > 0 then return out end
    local ok2, n = pcall(function() return #arr end)
    if ok2 and type(n) == "number" and n > 0 then
        for i = 1, n do
            local ok3, v = pcall(function() return arr[i] end)
            if ok3 then out[#out + 1] = v end
        end
    end
    return out
end

local function is_player_name(name)
    if not name then return false end
    local n = string.lower(name)
    return n:find("unit_player", 1, true) ~= nil
        or n:find("player_wukong", 1, true) ~= nil
        or n:find("bp_player", 1, true) ~= nil
end

local function add_vec(a, b)
    return { X = (a.X or 0) + (b.X or 0), Y = (a.Y or 0) + (b.Y or 0), Z = (a.Z or 0) + (b.Z or 0) }
end

local function vec_str(v)
    if v == nil then return "?" end
    local x = pget(v, "X") or pget(v, "mX")
    local y = pget(v, "Y") or pget(v, "mY")
    local z = pget(v, "Z") or pget(v, "mZ")
    return string.format("%.1f,%.1f,%.1f", tonumber(x) or 0, tonumber(y) or 0, tonumber(z) or 0)
end

local function actor_loc(a)
    if not is_valid(a) then return nil end
    return pcall_ret(function() return a:K2_GetActorLocation() end)
        or pcall_ret(function() return a:GetActorLocation() end)
end

local function dist_between(a, b)
    if not a or not b then return 1e18 end
    local ax = tonumber(pget(a, "X") or pget(a, "mX")) or 0
    local ay = tonumber(pget(a, "Y") or pget(a, "mY")) or 0
    local az = tonumber(pget(a, "Z") or pget(a, "mZ")) or 0
    local bx = tonumber(pget(b, "X") or pget(b, "mX")) or 0
    local by = tonumber(pget(b, "Y") or pget(b, "mY")) or 0
    local bz = tonumber(pget(b, "Z") or pget(b, "mZ")) or 0
    local dx, dy, dz = ax - bx, ay - by, az - bz
    return math.sqrt(dx * dx + dy * dy + dz * dz)
end

----------------------------------------------------------------------
-- 引擎对象
----------------------------------------------------------------------
local State = {
    enabled = false,          -- v1.7.1：默认关；Ctrl+Num1 打开（开=注册判定 hook）
    hooks_registered = false,
    loading = false,
    show_warn = false,        -- 蓝框（闪身）：打开 Mod 后默认不显示
    show_dmg = false,         -- 黄框（攻击）：打开 Mod 后默认不显示
    show_bpod = false,
    paused = false,
    global = 1.0,
    pending_apply = false,    -- 复原到 1.0 后还需要再套一次全局时钟
    sfx_seq = 0,              -- C# 侧的音效序号
    sfx_kind = "off",         -- "on" / "off"
    focus_lock = false,       -- v1.7.2：保持满棍势（C# 每 50ms 补满 Pevalue）
    invincible = false,       -- v1.10.0：真实免伤（C# 加 ImmueDamage；不再写 DmgDef）
    poise = false,            -- v1.10.0/v1.11.0：霸体（C# 用 ImmueStiff(17) 免疫硬直）
    judge_up = false,         -- v1.12.0：↑ 识破+退寸必成功（劈棍破棍式/戳棍退寸共用一键）
    spell_nocd = false,       -- v1.12.0：↓ 法术无冷却（原生 EBGUSimpleState.CancelSkillCD=33）
    judge_left = false,       -- ← 翻滚必闪身
    judge_right = false,      -- → 定身必瞬击
    focus_apply_seq = 0,      -- v1.8.9：Num6 -> C# 应用已保存的预设棍势
    atk_restore_seq = 0,      -- v1.12.13：Num/ -> C# 请求游戏原生属性刷新
    hp_preset_seq = 0,        -- v1.12.14：Num* -> C# 将当前血量一次性设为已保存目标
    menu_cmd_seq = 0,         -- C# 浮窗 -> Lua 的命令序号
    slow_back = nil,          -- Num1 进入慢速前的速度
    fast_back = nil,          -- Num4/Ctrl+Num5 进入快速前的速度
    slow_speed = 0.1,         -- v1.8.7：Num1 的预设值（F9 可改）
    fast_speed = 10.0,        -- v1.8.7：Ctrl+Num5/Num4 的预设值（F9 可改）
    pause_back = nil,
    last_montage = nil,
    last_snapshot_montage = nil,
    tick_busy = false,
    last_scan = 0,
    tick = 0,
    scanned_proj = {},
    diag_done = {},
    diag_tries = {},
    montage_diag_last = {},
    montage_assets_seen = {},
    pc = nil,
    pawn = nil,
    gs = nil,
}

----------------------------------------------------------------------
-- Custom check collision diagnostics
-- Logs the StaticMesh BodySetup (AggGeom) behind CheckComp_Custom.
-- Written only to collision_diag.log; no gameplay shapes are changed.
----------------------------------------------------------------------
local function diag_write(s)
    pcall(function()
        local f = io.open(COLLISION_DIAG, "a")
        if f then
            f:write(os.date("%Y-%m-%d %H:%M:%S") .. " " .. tostring(s) .. "\n")
            f:close()
        end
    end)
end

local function diag_num(v, fmt)
    local n = tonumber(v)
    if n == nil then return "?" end
    return string.format(fmt or "%.2f", n)
end

local function diag_rot(v)
    if v == nil then return "?" end
    local p = pget(v, "Pitch") or pget(v, "mPitch")
    local y = pget(v, "Yaw") or pget(v, "mYaw")
    local r = pget(v, "Roll") or pget(v, "mRoll")
    return string.format("%.1f,%.1f,%.1f", tonumber(p) or 0, tonumber(y) or 0, tonumber(r) or 0)
end

local function diag_name(v)
    if v == nil then return "?" end
    local n = pget(v, "Name")
    if n == nil then n = pcall_ret(function() return v:GetFName() end) end
    if n == nil then return "?" end
    local ok, s = pcall(function() return n:ToString() end)
    if ok and s ~= nil then return tostring(s) end
    return tostring(n)
end

local function diag_boxes(arr)
    local es = iter_array(arr)
    local out = { "n=" .. tostring(#es) }
    local lim = math.min(#es, 12)
    for i = 1, lim do
        local e = es[i]
        out[#out + 1] = string.format("[%d %s c=%s rot=%s xyz=%s/%s/%s]",
            i, diag_name(e), vec_str(pget(e, "Center")), diag_rot(pget(e, "Rotation")),
            diag_num(pget(e, "X"), "%.1f"), diag_num(pget(e, "Y"), "%.1f"), diag_num(pget(e, "Z"), "%.1f"))
    end
    if #es > lim then out[#out + 1] = "more=" .. tostring(#es - lim) end
    return table.concat(out, " ")
end

local function diag_spheres(arr)
    local es = iter_array(arr)
    local out = { "n=" .. tostring(#es) }
    local lim = math.min(#es, 12)
    for i = 1, lim do
        local e = es[i]
        out[#out + 1] = string.format("[%d %s c=%s r=%s]",
            i, diag_name(e), vec_str(pget(e, "Center")), diag_num(pget(e, "Radius"), "%.1f"))
    end
    if #es > lim then out[#out + 1] = "more=" .. tostring(#es - lim) end
    return table.concat(out, " ")
end

local function diag_sphyls(arr)
    local es = iter_array(arr)
    local out = { "n=" .. tostring(#es) }
    local lim = math.min(#es, 12)
    for i = 1, lim do
        local e = es[i]
        out[#out + 1] = string.format("[%d %s c=%s rot=%s r=%s len=%s]",
            i, diag_name(e), vec_str(pget(e, "Center")), diag_rot(pget(e, "Rotation")),
            diag_num(pget(e, "Radius"), "%.1f"), diag_num(pget(e, "Length"), "%.1f"))
    end
    if #es > lim then out[#out + 1] = "more=" .. tostring(#es - lim) end
    return table.concat(out, " ")
end

local function diag_tapered(arr)
    local es = iter_array(arr)
    local out = { "n=" .. tostring(#es) }
    local lim = math.min(#es, 12)
    for i = 1, lim do
        local e = es[i]
        out[#out + 1] = string.format("[%d %s c=%s rot=%s r0=%s r1=%s len=%s]",
            i, diag_name(e), vec_str(pget(e, "Center")), diag_rot(pget(e, "Rotation")),
            diag_num(pget(e, "Radius0"), "%.1f"), diag_num(pget(e, "Radius1"), "%.1f"),
            diag_num(pget(e, "Length"), "%.1f"))
    end
    if #es > lim then out[#out + 1] = "more=" .. tostring(#es - lim) end
    return table.concat(out, " ")
end

local function diag_convex(arr)
    local es = iter_array(arr)
    local out = { "n=" .. tostring(#es) }
    local lim = math.min(#es, 8)
    for i = 1, lim do
        local e = es[i]
        local vs = iter_array(pget(e, "VertexData"))
        local idx = iter_array(pget(e, "IndexData"))
        local minx, miny, minz = 1e18, 1e18, 1e18
        local maxx, maxy, maxz = -1e18, -1e18, -1e18
        for j = 1, #vs do
            local v = vs[j]
            local x = tonumber(pget(v, "X") or pget(v, "mX")) or 0
            local y = tonumber(pget(v, "Y") or pget(v, "mY")) or 0
            local z = tonumber(pget(v, "Z") or pget(v, "mZ")) or 0
            if x < minx then minx = x end
            if y < miny then miny = y end
            if z < minz then minz = z end
            if x > maxx then maxx = x end
            if y > maxy then maxy = y end
            if z > maxz then maxz = z end
        end
        out[#out + 1] = string.format("[%d %s verts=%d idx=%d bbox=%.1f..%.1f,%.1f..%.1f,%.1f..%.1f xf=%s]",
            i, diag_name(e), #vs, #idx, minx, maxx, miny, maxy, minz, maxz,
            vec_str(pcall_ret(function() return e.Transform.Translation end)))
    end
    if #es > lim then out[#out + 1] = "more=" .. tostring(#es - lim) end
    return table.concat(out, " ")
end

local function diag_describe_mesh(mesh)
    local out = {}
    local body = pget(mesh, "BodySetup")
    if not is_valid(body) then
        body = pcall_ret(function() return mesh:GetBodySetup() end)
    end
    if not is_valid(body) then
        out[#out + 1] = "body=INVALID"
        return table.concat(out, " ")
    end
    out[#out + 1] = "trace=" .. tostring(pget(body, "CollisionTraceFlag"))
    out[#out + 1] = "meshAll=" .. tostring(pget(body, "bMeshCollideAll"))
    out[#out + 1] = "doubleSided=" .. tostring(pget(body, "bDoubleSidedGeometry"))
    local agg = pget(body, "AggGeom")
    if agg == nil then
        out[#out + 1] = "agg=nil"
        return table.concat(out, " ")
    end
    out[#out + 1] = "sphere=" .. diag_spheres(pget(agg, "SphereElems"))
    out[#out + 1] = "box=" .. diag_boxes(pget(agg, "BoxElems"))
    out[#out + 1] = "sphyl=" .. diag_sphyls(pget(agg, "SphylElems"))
    out[#out + 1] = "taper=" .. diag_tapered(pget(agg, "TaperedCapsuleElems"))
    out[#out + 1] = "convex=" .. diag_convex(pget(agg, "ConvexElems"))
    return table.concat(out, " ")
end

local function diag_class_name(p)
    local c = pcall_ret(function() return p:GetClass() end)
    if is_valid(c) then
        local n = pcall_ret(function() return c:GetName() end)
        if n ~= nil and tostring(n) ~= "" then return tostring(n) end
        local fn = objname(c)
        if fn ~= "?" then return fn end
    end
    local full = objname(p)
    local m = full and full:match("([%w_]+_C)_%d+")
    if m then return m end
    return full or "?"
end

local function diag_custom_collision(p)
    local full = objname(p)
    if full:find("Default__", 1, true) then return end
    local cls = diag_class_name(p)
    if cls == "?" or State.diag_done[cls] then return end
    local custom = pget(p, "CustomCollisionComp")
    if not is_valid(custom) then
        custom = pcall_ret(function() return p:GetCustomCollisionComp() end)
    end
    if not is_valid(custom) then
        local tries = (State.diag_tries[cls] or 0) + 1
        State.diag_tries[cls] = tries
        if tries >= 5 then
            State.diag_done[cls] = true
            diag_write("NOCUSTOM class=" .. cls)
        end
        return
    end
    local mesh = pget(custom, "StaticMesh")
    if not is_valid(mesh) then
        local tries = (State.diag_tries[cls] or 0) + 1
        State.diag_tries[cls] = tries
        if tries >= 5 then
            State.diag_done[cls] = true
            diag_write("NOMESH class=" .. cls .. " comp=" .. objname(custom))
        end
        return
    end
    State.diag_done[cls] = true
    local msg = "CUSTOM class=" .. cls .. " comp=" .. objname(custom) ..
        " mesh=" .. objname(mesh) .. " " .. diag_describe_mesh(mesh)
    diag_write(msg)
end

local function diag_scan_custom()
    local arr = pcall_ret(FindAllOf, "BGUProjectileBaseActor")
    if arr == nil then arr = pcall_ret(FindAllOf, "BGUBulletBaseManaged") end
    if arr == nil then return end
    for _, p in ipairs(iter_array(arr)) do
        if is_valid(p) then
            local ok, err = pcall(diag_custom_collision, p)
            if not ok then diag_write("DIAGERR " .. tostring(err)) end
        end
    end
end

----------------------------------------------------------------------
-- Temporary montage / notify diagnostic (Little Li Dragon lightning).
-- Lists the active montage's notify classes so an unhooked damage
-- source can be identified instead of guessed.
----------------------------------------------------------------------
local function mdiag_write(s)
    pcall(function()
        local f = io.open(MONTAGE_DIAG, "a")
        if f then
            f:write(os.date("%Y-%m-%d %H:%M:%S") .. " " .. tostring(s) .. "\n")
            f:close()
        end
    end)
end

local function mdiag_classname(obj)
    if not is_valid(obj) then return "nil" end
    -- Do not call GetClass()/GetName(): some instanced notify objects have a
    -- null native UObject and GetName raises "UObject instance is nullptr".
    -- GetFullName() is already pcall-protected inside objname() and starts
    -- with the class name, e.g. "BANS_GSSweepCheck /Game/...:...".
    local full = objname(obj)
    local cls = full:match("^(%S+)")
    if cls and cls ~= "?" then return cls end
    return full
end

local function mdiag_name(v)
    if v == nil then return "?" end
    local ok, s = pcall(function() return v:ToString() end)
    if ok and s ~= nil then return tostring(s) end
    return tostring(v)
end

local function mdiag_notify_events(arr)
    local es = iter_array(arr)
    local out = {}
    local n = #es
    if n > 120 then n = 120 end
    for i = 1, n do
        local e = es[i]
        local ok, line = pcall(function()
            local obj = pget(e, "NotifyStateClass")
            if not is_valid(obj) then obj = pget(e, "Notify") end
            local cls = mdiag_classname(obj)
            local nm = mdiag_name(pget(e, "NotifyName"))
            local t = tonumber(pget(e, "DisplayTime")) or 0
            local d = tonumber(pget(e, "Duration")) or 0
            local extra = ""
            if cls == "BAN_GSTriggerEffect" then
                extra = string.format("{eid=%s,tt=%s}",
                    tostring(pcall_ret(pget, obj, "EffectID")),
                    tostring(pcall_ret(pget, obj, "TargetType")))
            elseif cls == "BANS_GSAddBuffByID" then
                extra = string.format("{buff=%s}",
                    tostring(pcall_ret(pget, obj, "BuffID")))
            end
            return string.format("%d:%s/%s@%.2f+%.2f", i, nm, cls, t, d) .. extra
        end)
        if ok then
            out[#out + 1] = line
        else
            out[#out + 1] = string.format("%d:ERR(%s)", i, tostring(line))
        end
    end
    return out
end

local function mdiag_unit(c, name)
    local m = pcall_ret(function() return c:GetCurrentMontage() end)
    local mname = is_valid(m) and objname(m) or "none"
    local okn, notifies = pcall(function()
        return mdiag_notify_events(pget(m, "Notifies"))
    end)
    if not okn then notifies = { "ERR(" .. tostring(notifies) .. ")" } end
    local mesh = pget(c, "Mesh")
    if not is_valid(mesh) then mesh = pcall_ret(function() return c:GetMesh() end) end
    local anim = nil
    if is_valid(mesh) then anim = pcall_ret(function() return mesh:GetAnimInstance() end) end
    local oka, active = pcall(function()
        return mdiag_notify_events(pget(anim, "ActiveAnimNotifyState"))
    end)
    if not oka then active = { "ERR(" .. tostring(active) .. ")" } end
    local sig = mname .. "|" .. table.concat(active, ",")
    if State.montage_diag_last[name] == sig then return end
    State.montage_diag_last[name] = sig
    mdiag_write("MONT unit=" .. name .. " montage=" .. mname ..
        " notifies=" .. table.concat(notifies, " ") ..
        " active=" .. table.concat(active, " "))
end

local function mdiag_scan()
    local any = false
    local count = 0
    local names = {}
    for _, cls in ipairs({ "BGUCharacter", "Unit_LYS_ChuiLong_01A_C", "BGUCharacterCS" }) do
        local chars = pcall_ret(FindAllOf, cls)
        for _, c in ipairs(iter_array(chars)) do
            count = count + 1
            if is_valid(c) then
                local n = objname(c)
                if #names < 8 then names[#names + 1] = n end
                if string.lower(n):find("chuilong", 1, true) then
                    any = true
                    local ok, err = pcall(mdiag_unit, c, n)
                    if not ok then mdiag_write("ERR " .. tostring(err)) end
                end
            end
        end
    end
    if not any and not State.montage_diag_no_match then
        State.montage_diag_no_match = true
        mdiag_write("CHARSCAN count=" .. tostring(count) ..
            " no_lys first=" .. table.concat(names, " | "))
    end
end

local function mdiag_all_montages()
    local arr = pcall_ret(FindAllOf, "AnimMontage")
    if not State.animscan_logged then
        State.animscan_logged = true
        mdiag_write("ANIMSCAN class=AnimMontage total=" ..
            tostring(arr == nil and -1 or #iter_array(arr)))
    end
    if arr == nil then return end
    for _, m in ipairs(iter_array(arr)) do
        if is_valid(m) then
            local n = objname(m)
            if string.lower(n):find("chuilong", 1, true) and not State.montage_assets_seen[n] then
                State.montage_assets_seen[n] = true
                local ok, notifies = pcall(function()
                    return mdiag_notify_events(pget(m, "Notifies"))
                end)
                if not ok then notifies = { "ERR(" .. tostring(notifies) .. ")" } end
                mdiag_write("MONTASSET name=" .. n ..
                    " notifies=" .. table.concat(notifies, " "))
            end
        end
    end
end

local function get_pc()
    if is_valid(State.pc) then return State.pc end
    State.pc = pcall_ret(FindFirstOf, "BP_B1PlayerController_C")
    if not is_valid(State.pc) then State.pc = pcall_ret(FindFirstOf, "PlayerController") end
    if is_valid(State.pc) then return State.pc end
    return nil
end

local function get_pawn()
    if is_valid(State.pawn) then return State.pawn end
    local pc = get_pc()
    if not pc then return nil end
    local pawn = pget(pc, "Pawn")
    if not is_valid(pawn) then pawn = pcall_ret(function() return pc:GetPawn() end) end
    if is_valid(pawn) then State.pawn = pawn; return pawn end
    return nil
end

local function get_world()
    local pc = get_pc()
    if not pc then return nil end
    local w = pcall_ret(function() return pc:GetWorld() end)
    if is_valid(w) then return w end
    return nil
end

local function get_gameplay_statics()
    if is_valid(State.gs) then return State.gs end
    State.gs = StaticFindObject("/Script/Engine.Default__GameplayStatics")
    if is_valid(State.gs) then return State.gs end
    return nil
end

local function set_custom(actor, x)
    if not is_valid(actor) then return false end
    local ok = pcall(function() actor.CustomTimeDilation = x end)
    if not ok then ok = pcall(function() actor:SetCustomTimeDilation(x) end) end
    return ok
end

----------------------------------------------------------------------
-- 速度 / 暂停（v1.8.x：BMWSpeed.dll 的 QPC speedhack；Lua 只写 control global）
----------------------------------------------------------------------
-- 0.1x / 10x / 加减速 都作用在同一个全局时钟上：世界、败阵、过场、粒子等会跟随。
-- 背包/换装这类 UI 动画是否跟随，取决于游戏 UI 是否用同一时钟；若实测不跟随，需要另做时间基加速。
-- Num1 = 慢速预设（默认 0.1x），Num4/Ctrl+Num5 = 快速预设（默认 10x），F9 可改并持久化。
local MIN_SPEED = 0.05
local MAX_SPEED = 20.0
local SLOW_SPEED = 0.1
local FAST_SPEED = 10.0

local function clamp_speed(v)
    if v ~= v then v = 1.0 end
    if v < MIN_SPEED then v = MIN_SPEED end
    if v > MAX_SPEED then v = MAX_SPEED end
    return math.floor(v * 100 + 0.5) / 100
end

local function fmt_speed(v)
    return string.format("%.2fx", v or 1.0)
end

-- v1.8.7：F9 可编辑 Num1 慢速 / Ctrl+Num5 快速预设；写文件跨局保留。
local function save_presets()
    pcall(function()
        local f = io.open(PRESETS, "w")
        if not f then return end
        f:write(string.format("slow=%.4f\nfast=%.4f\n", State.slow_speed or SLOW_SPEED, State.fast_speed or FAST_SPEED))
        f:close()
    end)
end

local function load_presets()
    pcall(function()
        local f = io.open(PRESETS, "r")
        if not f then return end
        local text = f:read("*a")
        f:close()
        local sv = text and text:match("slow=([%d%.eE+-]+)")
        local fv = text and text:match("fast=([%d%.eE+-]+)")
        if sv and tonumber(sv) then State.slow_speed = clamp_speed(tonumber(sv)) end
        if fv and tonumber(fv) then State.fast_speed = clamp_speed(tonumber(fv)) end
    end)
end

local function write_control()
    pcall(function()
        local f = io.open(CONTROL, "w")
        if not f then return end
        f:write(string.format("paused=%d\n", State.paused and 1 or 0))
        f:write(string.format("enabled=%d\n", State.enabled and 1 or 0))
        f:write(string.format("global=%.4f\n", State.global or 1.0))
        -- 兼容旧 C# 字段：玩家/Boss 不再单独调速，固定 1.0
        f:write("player=1.0000\n")
        f:write("boss=1.0000\n")
        -- 框的存活时钟跟全局倍速走（0.1x 时框活 10 倍真实时间）
        f:write(string.format("anim=%.4f\n", State.global or 1.0))
        f:write(string.format("tenx=%d\n", (math.abs((State.global or 1.0) - (State.fast_speed or FAST_SPEED)) < 0.001) and 1 or 0))
        f:write("player_idx=5\n")
        f:write("boss_idx=5\n")
        f:write(string.format("show_warn=%d\n", State.show_warn and 1 or 0))
        f:write(string.format("show_dmg=%d\n", State.show_dmg and 1 or 0))
        f:write(string.format("show_bpod=%d\n", State.show_bpod and 1 or 0))
        f:write(string.format("sfx_seq=%d\n", State.sfx_seq or 0))
        f:write(string.format("sfx_kind=%s\n", State.sfx_kind or "off"))
        f:write(string.format("focus_lock=%d\n", State.focus_lock and 1 or 0))
        f:write(string.format("invincible=%d\n", State.invincible and 1 or 0))
        f:write(string.format("poise=%d\n", State.poise and 1 or 0))
        f:write(string.format("judge_up=%d\n", State.judge_up and 1 or 0))
        f:write(string.format("spell_nocd=%d\n", State.spell_nocd and 1 or 0))
        f:write(string.format("judge_left=%d\n", State.judge_left and 1 or 0))
        f:write(string.format("judge_right=%d\n", State.judge_right and 1 or 0))
    f:write(string.format("focus_apply_seq=%d\n", State.focus_apply_seq or 0))
    f:write(string.format("atk_restore_seq=%d\n", State.atk_restore_seq or 0))
    f:write(string.format("hp_preset_seq=%d\n", State.hp_preset_seq or 0))
        f:write(string.format("slow_speed=%.4f\n", State.slow_speed or SLOW_SPEED))
        f:write(string.format("fast_speed=%.4f\n", State.fast_speed or FAST_SPEED))
        f:close()
    end)
end

local function set_speed_preset(kind, v)
    if v == nil then return end
    local nv = clamp_speed(v)
    local old = (kind == "slow") and State.slow_speed or State.fast_speed
    if math.abs(nv - (old or 1.0)) < 0.0005 then
        log("SPEED preset %s unchanged -> %s", kind, fmt_speed(nv))
        return
    end
    if kind == "slow" then State.slow_speed = nv else State.fast_speed = nv end
    save_presets()
    write_control()
    log("SPEED preset %s -> %s", kind, fmt_speed(nv))
end

local function apply_global()
    -- v1.8.1：速度改由 C# / BMWSpeed.dll（QueryPerformanceCounter speedhack）处理；1x 不安装钩子。
    -- 这里不再 SetGlobalTimeDilation，避免与 QPC speedhack 双重变速。
    return true
end

local function force_reset_actors()
    -- 把旧版本可能留在角色/投射物上的 CustomTimeDilation 清回 1.0，
    -- 否则全局倍速会和旧值相乘。
    set_custom(get_pawn(), 1.0)
    local chars = pcall_ret(FindAllOf, "BGUCharacter")
    for _, c in ipairs(iter_array(chars)) do
        if is_valid(c) then
            set_custom(c, 1.0)
            local ctrl = pcall_ret(function() return c:GetController() end)
            if is_valid(ctrl) then set_custom(ctrl, 1.0) end
        end
    end
    local projs = find_all_class("BGUBulletBaseManaged", "/Script/b1-Managed.BGUBulletBaseManaged")
    for _, p in ipairs(iter_array(projs)) do
        if is_valid(p) then set_custom(p, 1.0) end
    end
end

local function signal_sfx(on)
    State.sfx_seq = (State.sfx_seq or 0) + 1
    State.sfx_kind = on and "on" or "off"
end

local function set_speed(v, tag, sound_on)
    local old = State.global or 1.0
    local nv = clamp_speed(v)
    if math.abs(nv - old) < 0.0005 then
        log("SPEED %s unchanged -> %s", tostring(tag), fmt_speed(nv))
        return false
    end
    State.global = nv
    State.paused = false
    State.pending_apply = true
    signal_sfx(sound_on)
    apply_global()
    write_control()
    log("SPEED %s -> %s", tostring(tag), fmt_speed(State.global))
    return true
end

local function toggle_slow()
    local target = State.slow_speed or SLOW_SPEED
    if math.abs((State.global or 1.0) - target) < 0.001 then
        set_speed(State.slow_back or 1.0, "slow off", false)
    else
        State.slow_back = State.global or 1.0
        set_speed(target, "slow on", true)
    end
end

local function toggle_fast()
    local target = State.fast_speed or FAST_SPEED
    if math.abs((State.global or 1.0) - target) < 0.001 then
        set_speed(State.fast_back or 1.0, "fast off", false)
    else
        State.fast_back = State.global or 1.0
        set_speed(target, "fast on", true)
    end
end

local function speed_step(dir)
    local v = State.global or 1.0
    if dir > 0 then v = v * 2 else v = v / 2 end
    set_speed(v, dir > 0 and "speed +" or "speed -", dir > 0)
end

local function restore_speed()
    -- Num5 / Num.：复原键。不依赖其它状态，任何时候都回 1.0x。
    State.slow_back = nil
    State.fast_back = nil
    set_speed(1.0, "restore", false)
end

local function toggle_pause()
    if not State.paused then
        State.pause_back = State.global or 1.0
        State.paused = true
        State.global = 0.0001
        State.pending_apply = true
        signal_sfx(false)
        apply_global()
        write_control()
        log("PAUSE global=0.0001")
    else
        State.global = State.pause_back or 1.0
        State.paused = false
        State.pending_apply = true
        signal_sfx(true)
        apply_global()
        write_control()
        log("RESUME global=%s", fmt_speed(State.global))
    end
end

local function reset_all()
    State.global = 1.0
    State.paused = false
    State.pending_apply = true
    State.slow_back = nil
    State.fast_back = nil
    State.pause_back = nil
    signal_sfx(false)
    pcall(force_reset_actors)
    apply_global()
    write_control()
    log("RESET ALL speed=1.00x (display toggles unchanged)")
end

----------------------------------------------------------------------
-- 事件输出
----------------------------------------------------------------------
local event_ring = {}
local active = {}
local snapshot_hook = nil

local function ring_push(line)
    event_ring[#event_ring + 1] = line
    if #event_ring > 80 then table.remove(event_ring, 1) end
end

local function duration_ms(durWrap, npObj)
    local d = num_of(durWrap)
    if d and d > 0 and d < 100 then d = d * 1000 end
    if (not d or d <= 0) and npObj then
        local b = num_of(pget(npObj, "NotifyBeginTime"))
        local e = num_of(pget(npObj, "NotifyEndTime"))
        if b and e and e > b then d = (e - b) * 1000 end
    end
    if not d or d < 0 then d = 0 end
    return math.floor(d + 0.5)
end

local function emit(kind, self, np, durWrap)
    if not State.enabled and kind ~= "clear" then return end
    if State.loading then return end
    local g = pcall_ret(function() return self:get() end) or self
    if not is_valid(g) then return end
    local name = objname(g)
    local addr = addr_of(g)

    local ownerName, meshName, worldName = "?", "?", "?"
    local ownerAddr, meshAddr, worldAddr = "0", "0", "0"
    local npObj = pcall_ret(function() return np:get() end) or np
    if npObj then
        local owner = pget(npObj, "owner")
        if owner then ownerName = objname(owner); ownerAddr = addr_of(owner) end
        local mesh = pget(npObj, "MeshComp")
        if mesh then meshName = objname(mesh); meshAddr = addr_of(mesh) end
        local world = pget(npObj, "World")
        if world then worldName = objname(world); worldAddr = addr_of(world) end
    end
    local dur = duration_ms(durWrap, npObj)

    local line = string.format("%s\t%s\t%s\t%s\t%s\t%s\t%d\t%s\t%s\t%s\t%s",
        kind, name, addr, ownerName, meshName, worldName, dur, ownerAddr, meshAddr, worldAddr,
        os.date("%H:%M:%S"))
    write_event(line)
    ring_push(line)
    if kind ~= "end" then
        active[name] = { kind = kind, name = name, owner = ownerName, dur = dur, t = os.date("%H:%M:%S") }
    else
        active[name] = nil
    end
end

local function emit_actor(kind, actor, force)
    if not State.enabled or State.loading or not is_valid(actor) then return end
    local name = objname(actor)
    local addr = addr_of(actor)
    if not name or name == "?" or name:find("Default__", 1, true) then return end
    if addr == "0" then return end
    if kind == "proj" and State.scanned_proj[name] then return end
    -- v1.1：不再调 GetAttachParentActorCached。
    -- 空对象/正在销毁的对象上调用它会让 UE4SS 打 200+ 层栈的 hook error（日志 1.4MB 那种），
    -- 每次投射物 BeginPlay 都可能触发。GetOwner() 已经够用，拿不到就记 "?"。
    local owner = pcall_ret(function() return actor:GetOwner() end)
    local ownerName = objname(owner)
    local ownerAddr = addr_of(owner)
    local world = get_world()
    local worldName = objname(world)
    local worldAddr = addr_of(world)
    local line = string.format("%s\t%s\t%s\t%s\t%s\t%s\t0\t%s\t0\t%s",
        kind, name, addr, ownerName, "?", worldName, ownerAddr, worldAddr)
    write_event(line)
    ring_push(line)
    if kind == "proj" then
        State.scanned_proj[name] = true
        -- v1.7：倍速走全局，投射物不再单独挂 custom
        set_custom(actor, 1.0)
    end
end

----------------------------------------------------------------------
-- 伤害快照
----------------------------------------------------------------------
local function snapshot(reason)
    if State.loading then return end
    -- v1.1：快照里有 4 次 FindAllOf + 30KB 写盘，连续受击时会拖死游戏线程。
    -- 自动快照 2 秒最多一次；F9 手动不受限。
    if reason ~= "manual" then
        local now = os.time()
        if now - (State.last_snapshot_t or 0) < 2 then return end
        State.last_snapshot_t = now
    end
    local pawn = get_pawn()
    local ploc = actor_loc(pawn)
    if not ploc then return end
    local ts = os.date("%Y%m%d_%H%M%S")
    local path = BASE .. "/snapshot_" .. ts .. ".tsv"
    local f = io.open(path, "w")
    if not f then log("SNAPSHOT 无法写入 %s", path); return end
    local pname = objname(pawn)
    f:write(string.format("reason\t%s\ntime\t%s\nplayer\t%s\nplayer_loc\t%s\n\n", reason, os.date("%Y-%m-%d %H:%M:%S"), pname, vec_str(ploc)))

    f:write("== ACTIVE NOTIFY ==\n")
    for _, v in pairs(active) do
        f:write(string.format("%s\t%s\t%s\n", v.kind, v.name, v.owner))
    end

    f:write("\n== CHARACTERS <=40m ==\n")
    local chars = pcall_ret(FindAllOf, "BGUCharacter")
    for _, c in ipairs(iter_array(chars)) do
        if is_valid(c) then
            local loc = actor_loc(c)
            if loc then
                local d = dist_between(loc, ploc)
                if d <= 40000 then
                    local cn = objname(c)
                    local m = pcall_ret(function() return c:GetCurrentMontage() end)
                    f:write(string.format("%.0f\t%s\tmontage=%s\n", d, cn, objname(m)))
                end
            end
        end
    end

    f:write("\n== PROJECTILES <=60m ==\n")
    local projs = find_all_class("BGUBulletBaseManaged", "/Script/b1-Managed.BGUBulletBaseManaged")
    for _, p in ipairs(iter_array(projs)) do
        if is_valid(p) then
            local loc = actor_loc(p)
            if loc then
                local d = dist_between(loc, ploc)
                if d <= 60000 then
                    local cfg = pget(p, "ProjectileConfigInfoComp")
                    f:write(string.format("%.0f\t%s\tcfg=%s\tenable=%s\twarn=%s\text=%s\tsize=%s\ttrace=%s\tlaser=%s\n",
                        d, objname(p), objname(cfg),
                        tostring(pget(cfg, "bEnable")),
                        tostring(pget(cfg, "bEnableAttackWarning")),
                        tostring(pget(cfg, "AttackWarningExtendSize")),
                        tostring(pget(cfg, "Size")),
                        tostring(pget(cfg, "TraceLength")),
                        tostring(pget(cfg, "bDrawDebug_Laser"))))
                end
            end
        end
    end

    f:write("\n== DAMAGE CASTERS <=60m ==\n")
    local casters = find_all_class("BGUDamageCaster", "/Script/b1-Managed.BGUDamageCaster")
    for _, c in ipairs(iter_array(casters)) do
        if is_valid(c) then
            local loc = actor_loc(c)
            if loc then
                local d = dist_between(loc, ploc)
                if d <= 60000 then f:write(string.format("%.0f\t%s\n", d, objname(c))) end
            end
        end
    end

    f:write("\n== SCENE ITEMS <=25m (filtered) ==\n")
    local items = find_all_class("BGUSceneItemBase", "/Script/b1-Managed.BGUSceneItemBase")
    local count = 0
    for _, c in ipairs(iter_array(items)) do
        if is_valid(c) and count < 60 then
            local loc = actor_loc(c)
            if loc then
                local d = dist_between(loc, ploc)
                local n = objname(c)
                local ln = string.lower(n)
                if d <= 25000 and (ln:find("fire", 1, true) or ln:find("hit", 1, true) or ln:find("damage", 1, true)
                    or ln:find("explo", 1, true) or ln:find("bullet", 1, true) or ln:find("area", 1, true)
                    or ln:find("trap", 1, true) or ln:find("laser", 1, true)) then
                    f:write(string.format("%.0f\t%s\n", d, n))
                    count = count + 1
                end
            end
        end
    end

    f:write("\n== LIGHTNING FX / SKILL AREAS <=60m ==\n")
    local lfxs = find_all_class("BGULightningFXActorBase", "/Script/b1-Managed.BGULightningFXActorBase")
    for _, c in ipairs(iter_array(lfxs)) do
        if is_valid(c) then
            local loc = actor_loc(c)
            if loc then
                local d = dist_between(loc, ploc)
                if d <= 60000 then f:write(string.format("%.0f\t%s\n", d, objname(c))) end
            else
                f:write(string.format("?\t%s\n", objname(c)))
            end
        end
    end
    local areas = find_all_class("AFSkillArea", "/Script/b1-Managed.AFSkillArea")
    for _, a in ipairs(iter_array(areas)) do
        if is_valid(a) then f:write(string.format("AREA\t%s\n", objname(a))) end
    end

    f:write("\n== LAST EVENTS ==\n")
    for _, line in ipairs(event_ring) do f:write(line .. "\n") end
    f:close()
    log("SNAPSHOT %s -> %s", reason, path)
    write_event(string.format("snapshot\t%s\t0\t?\t?\t?\t0\t0\t0\t0", reason))
end
snapshot_hook = snapshot

----------------------------------------------------------------------
-- hook 注册
----------------------------------------------------------------------
local hooks = {
    { path = "/Script/b1-Managed.BANS_GSSweepCheck:GSNotifyBeginCS", cb = function(self, np, d) emit("sweep", self, np, d) end },
    { path = "/Script/b1-Managed.BANS_GSSweepCheck:GSNotifyEndCS", cb = function(self) emit("end", self, nil, nil) end },
    { path = "/Script/b1-Managed.BANS_GSAttackWarnning:GSNotifyBeginCS", cb = function(self, np, d) emit("warn", self, np, d) end },
    { path = "/Script/b1-Managed.BANS_GSAttackWarnning:GSNotifyEndCS", cb = function(self) emit("end", self, nil, nil) end },
    { path = "/Script/b1-Managed.BANS_GSSpawnBullets:GSNotifyBeginCS", cb = function(self, np, d) emit("spawn", self, np, d) end },
    { path = "/Script/b1-Managed.BANS_GSSpawnBullets:GSNotifyEndCS", cb = function(self) emit("end", self, nil, nil) end },
    { path = "/Script/b1-Managed.BANS_GSAISkillFeature:GSNotifyBeginCS", cb = function(self, np, d) emit("skillarea", self, np, d) end },
    { path = "/Script/b1-Managed.BAN_GSSpawnLightningActor:GSNotifyCS", cb = function(self, np, d) emit("banlightning", self, np, d) end },
    { path = "/Script/b1-Managed.BAN_SpawnLightningFXActor:GSNotifyCS", cb = function(self, np, d) emit("banlightningfx", self, np, d) end },
    { path = "/Script/b1-Managed.BAN_SpawnLightningFXActor_MultiSockets:GSNotifyCS", cb = function(self, np, d) emit("banlightningfxmulti", self, np, d) end },
    { path = "/Script/b1-Managed.BANS_GSCloseCollisionCompHitMove:GSNotifyBeginCS", cb = function(self, np, d) emit("closecomp_begin", self, np, d) end },
    { path = "/Script/b1-Managed.BANS_GSCloseCollisionCompHitMove:GSNotifyEndCS", cb = function(self) emit("end", self, nil, nil) end },
    { path = "/Script/b1-Managed.BANS_GSCloseHitMove:GSNotifyBeginCS", cb = function(self, np, d) emit("closehit_begin", self, np, d) end },
    { path = "/Script/b1-Managed.BANS_GSCloseHitMove:GSNotifyEndCS", cb = function(self) emit("end", self, nil, nil) end },
    { path = "/Script/b1-Managed.BANS_GSHitMoveCollisionScale:GSNotifyBeginCS", cb = function(self, np, d) emit("hitmovescale_begin", self, np, d) end },
    { path = "/Script/b1-Managed.BANS_GSHitMoveCollisionScale:GSNotifyEndCS", cb = function(self) emit("end", self, nil, nil) end },
    { path = "/Script/b1-Managed.BAN_GSTriggerEffect:GSNotifyCS", cb = function(self, np, d)
        emit("triggereffect", self, np, d)
        local g = pcall_ret(function() return self:get() end) or self
        if is_valid(g) then
            local full = objname(g)
            local eidv = pcall_ret(pget, g, "EffectID")
            local eid = pcall_ret(tonumber, eidv)
            local tt = pcall_ret(pget, g, "TargetType")
            local ttnum = pcall_ret(tonumber, tt)
            log("TRIGGEREFFECT name=%s eid=%s target=%s cmd=%s",
                full, tostring(eidv),
                tostring(tt),
                tostring(pcall_ret(pget, g, "Command")))
            if eid and State.enabled and not State.loading then
                local npObj = pcall_ret(function() return np:get() end) or np
                local owner = npObj and pcall_ret(pget, npObj, "owner")
                local world = npObj and pcall_ret(pget, npObj, "World")
                if is_valid(owner) then
                    local ownerAddr = addr_of(owner)
                    local ownerName = objname(owner)
                    local worldAddr, worldName = "0", "?"
                    if is_valid(world) then
                        worldAddr = addr_of(world)
                        worldName = objname(world)
                    end
                    write_event(string.format("skilltrigger\t%d\t%d\t%s\t%s\t%s\t%s",
                        math.floor(eid + 0.5), math.floor((ttnum or 0) + 0.5),
                        ownerAddr, ownerName, worldAddr, worldName))
                end
            end
        end
    end },
    { path = "/Script/b1-Managed.BANS_GSAddBuffByID:GSNotifyBeginCS", cb = function(self, np, d)
        emit("addbuff", self, np, d)
        local g = pcall_ret(function() return self:get() end) or self
        if is_valid(g) then
            log("ADDBUFF name=%s id=%s layer=%s", objname(g),
                tostring(pcall_ret(pget, g, "BuffID")),
                tostring(pcall_ret(pget, g, "BuffLayer")))
        end
    end },
    { path = "/Script/b1-Managed.BANS_GSAddBuffByID:GSNotifyEndCS", cb = function(self) emit("end", self, nil, nil) end },
}

-- v1.9.9: 2026-12-14 的 crash dumps 多次在 UE4SS.dll+0x67340f 崩在同一处
-- (RC::Unreal::UObjectBase + Lua UObject wrapper)，调用链经过
-- StaticConstructObject -> Lua。原来的 NotifyOnNewObject 和
-- BGUProjectileBaseActor:BeginPlay/OnConstruction/SpawnFinished/OnDead 回调会在
-- 对象刚构造/正在销毁时去访问 UObject；C# 侧已有 ScanProjectiles + BANS spawn
-- 触发扫描，投射物不需要这些 Lua 对象生命周期回调。
-- 这里保留 BANS notify hooks（黄框 damage shape 仍需要），不再注册对象生命周期 hook。

-- v1.7.1：Mod 关闭时不注册这些 UFunction hook，避免每招每段 Notify 都回调 Lua。
-- 打开时 RegisterHook 拿 preId/postId；关闭时用 UnregisterHook 注销。

local function register_all_hooks()
    if State.hooks_registered then return end
    State.hooks_registered = true
    local okn = 0
    for _, h in ipairs(hooks) do
        if h.pre == nil then
            local ok, pre, post = pcall(RegisterHook, h.path, h.cb)
            if ok and pre ~= nil then
                h.pre = pre
                h.post = post
                okn = okn + 1
                log("HOOK OK %s pre=%s post=%s", h.path, tostring(pre), tostring(post))
            else
                log("HOOK FAIL %s err=%s", h.path, tostring(pre))
            end
        else
            okn = okn + 1
        end
    end
    log("HOOKS ON (%d/%d)", okn, #hooks)
end

local function unregister_all_hooks()
    if not State.hooks_registered then return end
    State.hooks_registered = false
    local n = 0
    for _, h in ipairs(hooks) do
        if h.pre ~= nil then
            local ok, err = pcall(UnregisterHook, h.path, h.pre, h.post)
            if ok then n = n + 1 else log("UNHOOK FAIL %s err=%s", h.path, tostring(err)) end
            h.pre = nil
            h.post = nil
        end
    end
    log("HOOKS OFF (%d unregistered)", n)
end

----------------------------------------------------------------------
-- 扫描 / 主循环
----------------------------------------------------------------------
function find_all_class(short, full)
    local arr = pcall_ret(FindAllOf, short)
    if arr == nil and full then arr = pcall_ret(FindAllOf, full) end
    return arr
end

local function scan_projectiles()
    local projs = find_all_class("BGUBulletBaseManaged", "/Script/b1-Managed.BGUBulletBaseManaged")
    for _, p in ipairs(iter_array(projs)) do
        if is_valid(p) then
            local n = objname(p)
            if n ~= "?" and not State.scanned_proj[n] then
                emit_actor("proj", p)
            end
        end
    end
    local count = 0
    for _ in pairs(State.scanned_proj) do count = count + 1 end
    if count > 4000 then State.scanned_proj = {} end
end

local function check_hit_montage()
    local pawn = get_pawn()
    if not pawn then return end
    local m = pcall_ret(function() return pawn:GetCurrentMontage() end)
    local n = is_valid(m) and objname(m) or nil
    if n and n ~= State.last_montage then
        State.last_montage = n
        local ln = string.lower(n)
        if ln:find("behit", 1, true) or ln:find("_bh_", 1, true) then
            if State.last_snapshot_montage ~= n then
                State.last_snapshot_montage = n
                snapshot("auto_hit")
            end
        end
    elseif not n then
        State.last_montage = nil
    end
end

local function maintain()
    if State.tick_busy then return end
    State.tick_busy = true
    local ok, err = pcall(function()
        if State.loading then return end
        if type(poll_menu_cmd) == "function" then pcall(poll_menu_cmd) end
        State.tick = State.tick + 1
        -- 切图/菜单回来时 WorldSettings 的 dilation 可能被重置，低频补一次。
        -- 速度≠1.0 常驻补；刚复原到 1.0 时补一次（保证复原键生效），之后不再覆盖游戏自己的慢动作/暂停时钟。
        if State.tick % 30 == 0 and
           (State.pending_apply or math.abs((State.global or 1.0) - 1.0) > 0.0001) then
            if apply_global() then State.pending_apply = false end
        end
        if State.tick % 5 == 0 then write_control() end
        if State.enabled and State.tick % 5 == 0 then
            write_event("scan\t0\t0\t?\t?\t?\t0\t0\t0\t0")
        end
    end)
    if not ok then log("MAINTAIN %s", tostring(err)) end
    State.tick_busy = false
end

ExecuteWithDelay(12000, function()
    -- 先写日志：主菜单没有 pawn 时也不要让回调静默失败
    log("loaded v0.851; Mod默认关: Ctrl+Num1 开; Num1=慢速预设 Num4/Ctrl+Num5=快速预设 Num5=满棍势 Num6=预设棍势 Num7=霸体 Num8=真实无敌 Num.=倍速复原 Num/=恢复正常攻击力 Num*=当前血量设为预设 Num2=闪身判定框 Num3=攻击判定框; F9=功能与快捷键菜单; ↑识破+退寸 ↓法术无冷却 ←闪身 →瞬击")
    write_control()
end)

LoopAsync(100, function()
    if not State.tick_busy then
        local ok = pcall(function() ExecuteInGameThread(function() pcall(maintain) end) end)
        if not ok then pcall(maintain) end
    end
end)

----------------------------------------------------------------------
-- 热键（v1.7：小键盘；NumLock 必须开）
----------------------------------------------------------------------
local function bind(key, mods, fn)
    if type(mods) == "function" then fn = mods; mods = {} end
    local ok, err = pcall(function()
        RegisterKeyBind(key, mods or {}, function()
            local ok2 = pcall(function() ExecuteInGameThread(function() pcall(fn) end) end)
            if not ok2 then pcall(fn) end
        end)
    end)
    if not ok then log("BIND FAIL key=%s err=%s", tostring(key), tostring(err)) end
end

local CTRL = { ModifierKey.CONTROL }

local function toggle_mod()
    State.enabled = not State.enabled
    -- 打开/关闭 Mod 都先把两类框收起；打开后要分别按 Num2 / Num3
    State.show_warn = false
    State.show_dmg = false
    State.show_bpod = false
    if State.enabled then
        -- 先写 control，避免 hook 刚注册时 C# 还沿用旧的显示开关
        signal_sfx(true)
        write_control()
        register_all_hooks()
        write_event("scan\t0\t0\t?\t?\t?\t0\t0\t0\t0")
        log("MOD ON  (检测已启用: Num2=闪身判定框 Num3=攻击判定框 Num1=慢速预设 Num4/Ctrl+Num5=快速预设 Num5=满棍势 Num.=复原)")
    else
        unregister_all_hooks()
        signal_sfx(false)
        write_event("clear\t0\t0\t?\t?\t?\t0\t0\t0\t0")
        write_control()
        log("MOD OFF (检测 hook 已注销，判定框隐藏)")
    end
end

local function toggle_warn()
    if not State.enabled then log("MOD OFF：先按 Ctrl+Num1 打开 Mod"); return end
    State.show_warn = not State.show_warn
    signal_sfx(State.show_warn)
    write_control()
    log("闪身判定框(蓝) %s", State.show_warn and "开" or "关")
end

local function toggle_dmg()
    if not State.enabled then log("MOD OFF：先按 Ctrl+Num1 打开 Mod"); return end
    State.show_dmg = not State.show_dmg
    signal_sfx(State.show_dmg)
    write_control()
    log("攻击判定框(黄) %s", State.show_dmg and "开" or "关")
end

local function toggle_bpod()
    if not State.enabled then log("MOD OFF：先按 Ctrl+Num1 打开 Mod"); return end
    State.show_bpod = not State.show_bpod
    signal_sfx(State.show_bpod)
    write_control()
    log("BPOD 身体框 %s", State.show_bpod and "开" or "关")
end

-- v1.7.2：Num5 = 保持满棍势（风灵“无限棍势”）。
-- 不管检测开关是否打开都能用；C# 每 50ms 读 Pevalue/PevalueMax，低于上限就写回上限。
local function set_focus_lock(want)
    want = want and true or false
    if State.focus_lock == want then return end
    State.focus_lock = want
    signal_sfx(want)
    write_control()
    log("KEEP FOCUS %s", want and "ON" or "OFF")
end

local function toggle_focus_lock()
    set_focus_lock(not State.focus_lock)
end

-- v1.8.9：F9 “棍势 应用”会同时保存预设目标；Num6 只请求 C# 做一次 Pevalue 写入，不锁。
local function apply_focus_preset()
    State.focus_apply_seq = (State.focus_apply_seq or 0) + 1
    write_control()
    log("FOCUS preset hotkey seq=%d", State.focus_apply_seq)
end

-- v1.12.13：Num/ = 恢复正常攻击力。只发刷新请求，不碰倍速、血量、棍势。
local function request_restore_normal_attack()
    State.atk_restore_seq = (State.atk_restore_seq or 0) + 1
    signal_sfx(false)
    write_control()
    log("RESTORE NORMAL ATK hotkey seq=%d", State.atk_restore_seq)
end

-- v1.12.14：Num* = 一次性将当前血量设为 F9 最近保存的目标；不锁，不碰 HpMax/棍势/倍速。
local function request_apply_hp_preset()
    State.hp_preset_seq = (State.hp_preset_seq or 0) + 1
    signal_sfx(true)
    write_control()
    log("APPLY HP PRESET hotkey seq=%d", State.hp_preset_seq)
end

-- v1.10.0/v1.11.0：无敌 = 游戏原生 ImmueDamage(1) 真实免伤；不再写 DmgDef。
-- 热键 Num8（与 Num7 霸体相邻）；菜单里也有切换按钮。
local function set_invincible(want)
    want = want and true or false
    if State.invincible == want then return end
    State.invincible = want
    signal_sfx(want)
    write_control()
    log("INVINCIBLE %s", want and "ON" or "OFF")
end

local function toggle_invincible()
    set_invincible(not State.invincible)
end

-- v1.10.0/v1.11.0：霸体 = C# 使用游戏原生 ImmueStiff(17) 免疫硬直。
local function set_poise(want)
    want = want and true or false
    if State.poise == want then return end
    State.poise = want
    signal_sfx(want)
    write_control()
    log("POISE %s", want and "ON" or "OFF")
end

local function toggle_poise()
    set_poise(not State.poise)
end

-- v1.11.0：四箭头判定修改（再按一次关闭）
local function set_judge(name, want)
    want = want and true or false
    if State[name] == want then return end
    State[name] = want
    signal_sfx(want)
    write_control()
    log("JUDGE %s %s", name, want and "ON" or "OFF")
end

local function toggle_judge(name)
    set_judge(name, not State[name])
end

-- v1.12.0：↓ = 法术无冷却（原生 CancelSkillCD 状态；由 C# 在游戏线程加/删）
local function set_spell_nocd(want)
    want = want and true or false
    if State.spell_nocd == want then return end
    State.spell_nocd = want
    signal_sfx(want)
    write_control()
    log("SPELLNOCD %s", want and "ON" or "OFF")
end

local function toggle_spell_nocd()
    set_spell_nocd(not State.spell_nocd)
end

-- 最常用：Num1 进慢速预设（默认 0.1x），再按一次回原速（先注册普通键，再注册 Ctrl 组合）
bind(Key.NUM_ONE, function() toggle_slow() end)

-- 总开关：默认关；Ctrl+Num1 打开（开=注册判定 hook，关=注销）
-- 注意：本机 UE4SS 3.x 把 Key.NUM_ZERO 错映射成 Numpad9，不能用 Num0。
bind(Key.NUM_ONE, CTRL, function() toggle_mod() end)

-- 分类开关：只隐藏/显示，不控制检测；Mod 打开后默认都不显示
bind(Key.NUM_TWO, function() toggle_warn() end)       -- 闪身（蓝）
bind(Key.NUM_THREE, function() toggle_dmg() end)      -- 攻击（黄）
bind(Key.NUM_FOUR, function() toggle_fast() end)      -- 10x 切换

-- 风灵速通常用两项：
--   Num5     = 保持满棍势（不是加一次，是每 50ms 补满）
--   Ctrl+Num5 = 加速到快速预设（默认 10x）
bind(Key.NUM_FIVE, function() toggle_focus_lock() end)
bind(Key.NUM_FIVE, CTRL, function() toggle_fast() end)
bind(Key.NUM_SIX, function() apply_focus_preset() end)   -- 回到 F9 保存的预设棍势（一次）

-- 全局加减速（x2 / ÷2）
bind(Key.ADD, function() speed_step(1) end)
bind(Key.SUBTRACT, function() speed_step(-1) end)

-- 复原键：Num.；任何时候都回 1.0x（Num5 已让给“保持满棍势”）
bind(Key.DECIMAL, function() restore_speed() end)

-- 不常用
bind(Key.NUM_THREE, CTRL, function() toggle_bpod() end)
bind(Key.DIVIDE, CTRL, function() toggle_pause() end)
bind(Key.DECIMAL, CTRL, function() reset_all() end)
bind(Key.DIVIDE, function() request_restore_normal_attack() end)
bind(Key.MULTIPLY, function() request_apply_hp_preset() end)

-- 霸体：Num7（与现有 Num 热键簇一致）
bind(Key.NUM_SEVEN, function() toggle_poise() end)

-- 无敌：Num8（紧邻霸体 Num7）
bind(Key.NUM_EIGHT, function() toggle_invincible() end)

-- v1.12.0：箭头判定修改
bind(Key.UP_ARROW, function() toggle_judge("judge_up") end)       -- 识破+退寸必成功
bind(Key.DOWN_ARROW, function() toggle_spell_nocd() end)          -- 法术无冷却
bind(Key.LEFT_ARROW, function() toggle_judge("judge_left") end) -- 翻滚必闪身
bind(Key.RIGHT_ARROW, function() toggle_judge("judge_right") end) -- 定身必瞬击

-- C# 浮窗 -> Lua 命令（文件尾部一行 = seq<TAB>cmd）
function poll_menu_cmd()
    local ok, text = pcall(function()
        local f = io.open(MENU_CMD, "r")
        if not f then return nil end
        local s = f:read("*a")
        f:close()
        return s
    end)
    if not ok or not text then return end
    local seqs, cmd = text:match("^(%d+)\t([^\r\n]+)")
    local seq = tonumber(seqs)
    if not seq or seq <= (State.menu_cmd_seq or 0) then return end
    State.menu_cmd_seq = seq
    if cmd == "speed_safe" then
        -- v1.10.0：C# 检测到暂停/退出/1s 无 tick，先把 QPC 降到 1x 后通知这里，
        -- 再由 Lua 把状态和 control 写回 1x；不改其它人物/开关状态。
        State.slow_back = nil
        State.fast_back = nil
        State.pause_back = nil
        local changed = set_speed(1.0, "safe reset", false)
        if not changed then write_control() end
        log("SPEED SAFE applied -> 1.00x")
        return
    end
    local sv = cmd:match("^speed=(.+)$")
    if sv then
        local v = tonumber(sv)
        if v then
            local old = State.global or 1.0
            set_speed(v, "menu", v > old)
        end
        return
    end
    local ss = cmd:match("^slow_speed=(.+)$")
    if ss then set_speed_preset("slow", tonumber(ss)); return end
    local fs = cmd:match("^fast_speed=(.+)$")
    if fs then set_speed_preset("fast", tonumber(fs)); return end
    if cmd == "slow_toggle" then toggle_slow(); return end
    if cmd == "fast_toggle" then toggle_fast(); return end
    if cmd == "mod_toggle" then toggle_mod(); return end
    if cmd == "show_warn=toggle" then toggle_warn(); return end
    if cmd == "show_dmg=toggle" then toggle_dmg(); return end
    if cmd == "show_bpod=toggle" then toggle_bpod(); return end
    if cmd == "focus_lock=toggle" then toggle_focus_lock(); return end
    if cmd == "invincible=toggle" then toggle_invincible(); return end
    if cmd == "poise=toggle" then toggle_poise(); return end
    if cmd == "spell_nocd=toggle" then toggle_spell_nocd(); return end
    local fl = cmd:match("^focus_lock=([01])$")
    if fl then set_focus_lock(fl == "1"); return end
    local iv = cmd:match("^invincible=([01])$")
    if iv then set_invincible(iv == "1"); return end
    local ps = cmd:match("^poise=([01])$")
    if ps then set_poise(ps == "1"); return end
    local sn = cmd:match("^spell_nocd=([01])$")
    if sn then set_spell_nocd(sn == "1"); return end
end

-- 注意：RegisterLoadMapPreHook/PostHook 会让后续 RegisterHook 抛 C++ 异常（0xe06d7363），
-- v1.5.1 已移除；切图保护改由 C# 的 world 变化检测 + Lua 的 is_valid 检查承担。

-- 启动时先记住旧菜单命令的序号，避免重放上一局最后一条
pcall(function()
    local f = io.open(MENU_CMD, "r")
    if f then
        local s = f:read("*a")
        f:close()
        local seq = s and s:match("^(%d+)")
        State.menu_cmd_seq = tonumber(seq) or 0
    end
end)

-- 启动时先读速度预设，再写入一次 control
load_presets()
write_control()
log("SPEED presets slow=%s fast=%s", fmt_speed(State.slow_speed or SLOW_SPEED), fmt_speed(State.fast_speed or FAST_SPEED))
log("BMWHitbox loaded; events=%s", EVENTS)
