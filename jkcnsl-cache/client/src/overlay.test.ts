import { describe, expect, it } from 'vitest'
import { TrackManager } from './overlay'

const CW = 1000
const D = 4000

describe('TrackManager.canFollow', () => {
  it('前のコメントが入り切る前は続けられない', () => {
    const prev = { start: 0, duration: D, width: 300 }
    expect(TrackManager.canFollow(prev, { start: 100, duration: D, width: 100 }, CW)).toBe(false)
  })

  it('同じ長さのコメントは前が入り切って間隔が空けば続けられる', () => {
    const prev = { start: 0, duration: D, width: 300 }
    // 速度 = (1000 + 300 + 20) / 4000 = 0.33px/ms、末尾が 8px 入るのは約 933ms 後
    expect(TrackManager.canFollow(prev, { start: 1000, duration: D, width: 300 }, CW)).toBe(true)
  })

  it('後から来た長い（速い）コメントが追いつくなら続けられない', () => {
    const prev = { start: 0, duration: D, width: 100 }
    expect(TrackManager.canFollow(prev, { start: 500, duration: D, width: 900 }, CW)).toBe(false)
  })

  it('前のコメントが抜けた後なら続けられる', () => {
    const prev = { start: 0, duration: D, width: 100 }
    expect(TrackManager.canFollow(prev, { start: D, duration: D, width: 900 }, CW)).toBe(true)
  })
})

describe('TrackManager.allocate', () => {
  it('重なる段を避けて次の段を使い、全段埋まったら最も早く空く段に重ねる', () => {
    const tm = new TrackManager(2, 30)
    expect(tm.allocate(500, CW, 0, D)).toBe(0)
    expect(tm.allocate(100, CW, 10, D)).toBe(30)
    // 両段とも直前に出たばかり。末尾が早く抜けるのは短い 100px の段
    expect(tm.allocate(100, CW, 20, D)).toBe(30)
  })
})
