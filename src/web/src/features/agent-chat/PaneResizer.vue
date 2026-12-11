<script setup lang="ts">
const props = defineProps<{
  side: 'left' | 'right'
  value: number
  min: number
  max: number
  dragging: boolean
  testId: string
  label: string
}>()

const emit = defineEmits<{
  'drag-start': [event: PointerEvent]
  step: [deltaPx: number]
  reset: []
  bound: [target: 'min' | 'max']
}>()

function onKeydown(event: KeyboardEvent): void {
  const stepSize = event.shiftKey ? 48 : 16
  if (event.key === 'ArrowLeft') {
    event.preventDefault()
    emit('step', props.side === 'left' ? -stepSize : stepSize)
  } else if (event.key === 'ArrowRight') {
    event.preventDefault()
    emit('step', props.side === 'left' ? stepSize : -stepSize)
  } else if (event.key === 'Home') {
    event.preventDefault()
    emit('bound', 'min')
  } else if (event.key === 'End') {
    event.preventDefault()
    emit('bound', 'max')
  }
}
</script>

<template>
  <div
    class="agw-pane-resizer"
    :class="{ 'is-dragging': props.dragging }"
    role="separator"
    aria-orientation="vertical"
    tabindex="0"
    :aria-label="props.label"
    :aria-valuenow="Math.round(props.value)"
    :aria-valuemin="props.min"
    :aria-valuemax="props.max"
    :data-testid="props.testId"
    @pointerdown="emit('drag-start', $event)"
    @dblclick="emit('reset')"
    @keydown="onKeydown"
  />
</template>

<style scoped>
.agw-pane-resizer {
  position: relative;
  width: 1px;
  flex: 0 0 1px;
  background: var(--border);
  cursor: col-resize;
  z-index: 20;
  touch-action: none;
}

/* 8px invisible hit area centered on the 1px hairline border */
.agw-pane-resizer::before {
  content: '';
  position: absolute;
  top: 0;
  bottom: 0;
  left: -4px;
  right: -4px;
  background: transparent;
}

.agw-pane-resizer::after {
  content: '';
  position: absolute;
  top: 0;
  bottom: 0;
  left: 0;
  width: 2px;
  transform: translateX(-0.5px);
  background: transparent;
  transition: background-color var(--duration-fast) var(--ease-out);
  pointer-events: none;
}

@media (hover: hover) and (pointer: fine) {
  .agw-pane-resizer:hover::after {
    background: var(--primary);
  }
}

.agw-pane-resizer:focus-visible {
  outline: none;
}

.agw-pane-resizer:focus-visible::after,
.agw-pane-resizer.is-dragging::after {
  background: var(--primary);
}
</style>
