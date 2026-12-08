-- apply_state.lua   KEYS[1]=vehicle:<id>  ARGV[1]=state  ARGV[2]=updated_at (us)
local key, state, ts = KEYS[1], ARGV[1], ARGV[2]
local function bytes_lt(a, b)
  for i = 1, math.min(#a, #b) do
    local x, y = string.byte(a, i), string.byte(b, i)
    if x ~= y then return x < y end
  end
  return #a < #b
end
local function deleted_flag(updated_at, deleted_at)
  if deleted_at and (not updated_at or tonumber(updated_at) <= tonumber(deleted_at)) then return '1' end
  return '0'
end
local cur = redis.call('HMGET', key, 'updated_at', 'state', 'deleted_at')
local n = tonumber(ts)
if not cur[1] or n > tonumber(cur[1]) or (n == tonumber(cur[1]) and bytes_lt(cur[2], state)) then
  redis.call('HSET', key, 'state', state, 'updated_at', ts)
  cur[1] = ts
end
redis.call('HSET', key, 'deleted', deleted_flag(cur[1], cur[3]))
