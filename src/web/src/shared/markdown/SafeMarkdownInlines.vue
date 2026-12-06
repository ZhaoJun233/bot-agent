<script setup lang="ts">
import type { MarkdownInline } from './parse-markdown'

defineOptions({ name: 'SafeMarkdownInlines' })

defineProps<{
  inlines: readonly MarkdownInline[]
}>()
</script>

<template>
  <template v-for="(node, idx) in inlines" :key="idx">
    <template v-if="node.type === 'text'">{{ node.text }}</template>
    <code v-else-if="node.type === 'code'">{{ node.text }}</code>
    <strong v-else-if="node.type === 'strong'"><SafeMarkdownInlines :inlines="node.children" /></strong>
    <em v-else-if="node.type === 'em'"><SafeMarkdownInlines :inlines="node.children" /></em>
    <a
      v-else-if="node.type === 'link'"
      class="safe-md-link"
      :href="node.href"
      target="_blank"
      rel="noopener noreferrer"
    >{{ node.text }}</a>
  </template>
</template>
