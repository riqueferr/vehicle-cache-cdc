-- apply_position.lua   KEYS[1]=vehicle:<id>  ARGV[1]=position_id  ARGV[2]=lat  ARGV[3]=lng  ARGV[4]=recorded_at (us)
local key, pid, lat, lng, ts = KEYS[1], ARGV[1], ARGV[2], ARGV[3], ARGV[4]
local function deleted_flag(updated_at, deleted_at)
  if deleted_at and (not updated_at or tonumber(updated_at) <= tonumber(deleted_at)) then return '1' end
  return '0'
end
local cur = redis.call('HMGET', key, 'recorded_at', 'position_id', 'deleted_at', 'updated_at')
local r = tonumber(ts)
local after_delete = not cur[3] or r > tonumber(cur[3])
local newer = not cur[1] or r > tonumber(cur[1]) or (r == tonumber(cur[1]) and tonumber(pid) > tonumber(cur[2]))
if after_delete and newer then
  redis.call('HSET', key, 'lat', lat, 'lng', lng, 'recorded_at', ts, 'position_id', pid)
end
redis.call('HSET', key, 'deleted', deleted_flag(cur[4], cur[3]))
