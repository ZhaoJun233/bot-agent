<script setup lang="ts">
import { computed, onBeforeUnmount, ref } from 'vue'
import { parseMarkdown } from './parse-markdown'
import SafeMarkdownBlocks from './SafeMarkdownBlocks.vue'

defineOptions({ name: 'SafeMarkdown' })

const props = defineProps<{
  text: string
}>()

const blocks = computed(() => parseMarkdown(props.text))
const copiedKey = ref<number | null>(null)
let copyTimer: ReturnType<typeof setTimeout> | null = null

async function copyCode(key: number, code: string): Promise<void> {
  try {
    await globalThis.navigator?.clipboard?.writeText(code)
    copiedKey.value = key
    if (copyTimer !== null) clearTimeout(copyTimer)
    copyTimer = setTimeout(() => {
      copiedKey.value = null
      copyTimer = null
    }, 1800)
  } catch {
    copiedKey.value = null
  }
}

onBeforeUnmount(() => {
  if (copyTimer !== null) {
    clearTimeout(copyTimer)
    copyTimer = null
  }
})
</script>

<template>
  <div class="safe-md">
    <SafeMarkdownBlocks
      :blocks="blocks"
      :copied-key="copiedKey"
      @copy="copyCode"
    />
  </div>
</template>
