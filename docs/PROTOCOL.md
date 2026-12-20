# wire protocol

line based tcp, one message per line, default port 27055. network threads only enqueue, the game thread drains in `Pump()`.

## session
| message | who | what |
|---|---|---|
| `HELLO\|proto\|name` | guest | first line after connect |
| `WELCOME\|proto\|name` | host | accepted |
| `REJECT\|reason` | host | wrong protocol version etc |
| `PING\|t` / `PONG\|t` | both | latency, shown in the status line |

## game sync
| message | who | what |
|---|---|---|
| `SEED\|n` | host | global rng seed, sent on connect |
| `READY` | both | "i am in a real scene", repeated every 2 s |
| `CHAR\|x,y\|base64` | both | protobuf `CharacterInstance` of your own runner + the tile it stands on |
| `CHK\|applied\|idle\|rngstate\|dump` | both | state hash, peers log `SYNC OK` / `DESYNC` |
| `CMD\|id\|payload` | both | one game command, ids are `H<n>` (host) / `G<n>` (guest). rng is reseeded from the id before it runs on both sides |

## command payloads
| payload | meaning |
|---|---|
| `MOV\|uid,x,y` | a runner walks (player click) |
| `ENDP\|uid` | a runner ends its turn |
| `AAT\|src,tgt,item,ability,spendAP,toHit` | ability on a unit (also every enemy attack, host only) |
| `AAL\|src,x,y,item,ability` | ability on a tile |
| `NMOV\|uid,x,y` | an AI unit moves (host AI only, guest replays with a warp) |
| `NEND\|uid` | an AI unit ends its turn |
| `WARP\|uid,x,y` | host teleports a unit |
| `INT\|uid\|key\|role` | a runner interacts with an object (talk, door, pickup) |
| `CVS\|sel,n` `CVS\|cont` `CVS\|sub,text` `CVS\|back` | conversation input from the side that controls it |
| `POP\|button` `IPOP\|button` | a popup / item popup button press |

unit ids on the wire use the hosts numbering: the hosts runner is 101, the guests is 900. the guest maps its own runner to 900 locally.
