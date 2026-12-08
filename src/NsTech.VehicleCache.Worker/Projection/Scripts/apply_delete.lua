-- apply_delete.lua   KEYS[1]=vehicle:<id>  ARGV[1]=deleted_at (us)
local key, ts = KEYS[1], ARGV[1]
local function deleted_flag(updated_at, deleted_at)
  if deleted_at and (not updated_at or tonumber(updated_at) <= tonumber(deleted_at)) then return '1' end
  return '0'
end
local cur = redis.call('HMGET', key, 'deleted_at', 'updated_at', 'recorded_at')
if not cur[1] or tonumber(ts) > tonumber(cur[1]) then
  redis.call('HSET', key, 'deleted_at', ts)
  cur[1] = ts
end
if cur[3] and tonumber(cur[3]) <= tonumber(cur[1]) then
  redis.call('HDEL', key, 'lat', 'lng', 'recorded_at', 'position_id')
end
redis.call('HSET', key, 'deleted', deleted_flag(cur[2], cur[1]))
