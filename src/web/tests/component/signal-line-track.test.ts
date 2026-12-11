import { describe, expect, it } from 'vitest'
import { mount } from '@vue/test-utils'
import SignalLineTrack from '../../src/shared/ui/SignalLineTrack.vue'

describe('SignalLineTrack', () => {
  it('渲染站点节点与连接轨线并正确映射色调', () => {
    const wrapper = mount(SignalLineTrack, {
      props: {
        ariaLabel: '测试运行拓扑轨线',
        stops: [
          { id: 'hub', label: '控制中枢', meta: '已就绪', tone: 'ok' },
          { id: 'channels', label: '消息通道', meta: '1/2', tone: 'warn' },
          { id: 'backup', label: '数据库热备', meta: '热备异常', tone: 'bad' },
        ],
      },
    })

    const stops = wrapper.findAll('.sig-stop')
    const tracks = wrapper.findAll('.sig-track')
    expect(stops).toHaveLength(3)
    expect(tracks).toHaveLength(2)

    expect(stops[0]!.attributes('data-tone')).toBe('ok')
    expect(stops[0]!.text()).toContain('控制中枢')
    expect(stops[0]!.text()).toContain('已就绪')
    expect(stops[1]!.attributes('data-tone')).toBe('warn')
    expect(stops[2]!.attributes('data-tone')).toBe('bad')

    expect(tracks[0]!.attributes('data-track-tone')).toBe('warn')
    expect(tracks[1]!.attributes('data-track-tone')).toBe('bad')
  })
})
