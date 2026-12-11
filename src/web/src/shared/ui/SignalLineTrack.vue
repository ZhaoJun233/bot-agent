<script setup lang="ts">
export interface SignalLineStop {
  id: string
  label: string
  meta?: string
  tone?: 'ok' | 'warn' | 'bad' | 'active' | 'neutral'
}

const props = withDefaults(defineProps<{
  stops: readonly SignalLineStop[]
  ariaLabel?: string
}>(), {
  ariaLabel: '运行拓扑轨线',
})

function trackTone(index: number): SignalLineStop['tone'] {
  const current = props.stops[index]?.tone ?? 'neutral'
  const next = props.stops[index + 1]?.tone ?? 'neutral'
  if (current === 'bad' || next === 'bad') return 'bad'
  if (current === 'warn' || next === 'warn') return 'warn'
  if (current === 'active' || next === 'active') return 'active'
  if (current === 'ok' && next === 'ok') return 'ok'
  return 'neutral'
}
</script>

<template>
  <div class="signal-line" role="list" :aria-label="props.ariaLabel">
    <template v-for="(stop, index) in props.stops" :key="stop.id">
      <div class="sig-stop" role="listitem" :data-stop-id="stop.id" :data-tone="stop.tone ?? 'neutral'">
        <span class="sig-dot" aria-hidden="true" />
        <span class="sig-label">{{ stop.label }}</span>
        <span v-if="stop.meta" class="sig-meta mono">{{ stop.meta }}</span>
      </div>
      <span
        v-if="index < props.stops.length - 1"
        class="sig-track"
        :data-track-tone="trackTone(index)"
        aria-hidden="true"
      />
    </template>
  </div>
</template>
