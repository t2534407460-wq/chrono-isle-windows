local json = require "cjson.safe"
-- auth_request has validated this same bearer against the island service.
local auth = ngx.var.http_authorization or ""
local payload = auth:match("^[Bb][Ee][Aa][Rr][Ee][Rr] +[%w_%-]+%.([%w_%-]+)%.[%w_%-]+$")
if not payload then return ngx.exit(401) end
local encoded = payload:gsub("-", "+"):gsub("_", "/")
local decoded = ngx.decode_base64(encoded)
local claims = decoded and json.decode(decoded)
if not claims or type(claims.sub) ~= "string" then return ngx.exit(401) end

local file = io.open("/www/private/chronoisle-smes/bindings.json", "rb")
if not file then return ngx.exit(503) end
local contents = file:read("*a")
file:close()
local config = json.decode(contents)
if not config or type(config.accounts) ~= "table" or type(config.url) ~= "string" then
    return ngx.exit(503)
end
local owner = claims.sub:lower()
local assignee = config.accounts[owner]
if assignee ~= nil and (type(assignee) ~= "string" or assignee == "") then return ngx.exit(503) end
ngx.say(json.encode({ownerId = owner, assignee = assignee or json.null,
                     url = assignee and config.url or json.null}))
