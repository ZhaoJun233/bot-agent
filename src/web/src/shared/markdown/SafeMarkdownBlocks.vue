<script setup lang="ts">
import type { MarkdownBlock } from './parse-markdown'
import SafeMarkdownInlines from './SafeMarkdownInlines.vue'

defineOptions({ name: 'SafeMarkdownBlocks' })

defineProps<{
  blocks: readonly MarkdownBlock[]
  copiedKey: number | null
  depth?: number
}>()

const emit = defineEmits<{
  copy: [key: number, code: string]
}>()
</script>

<template>
  <template v-for="(block, idx) in blocks" :key="`${depth ?? 0}-${idx}`">
    <h2 v-if="block.type === 'heading' && block.level === 1" class="safe-md-heading safe-md-h2">
      <SafeMarkdownInlines :inlines="block.inlines" />
    </h2>
    <h3 v-else-if="block.type === 'heading' && block.level === 2" class="safe-md-heading safe-md-h3">
      <SafeMarkdownInlines :inlines="block.inlines" />
    </h3>
    <h4 v-else-if="block.type === 'heading' && block.level === 3" class="safe-md-heading safe-md-h4">
      <SafeMarkdownInlines :inlines="block.inlines" />
    </h4>
    <h5 v-else-if="block.type === 'heading' && block.level === 4" class="safe-md-heading safe-md-h5">
      <SafeMarkdownInlines :inlines="block.inlines" />
    </h5>
    <h6 v-else-if="block.type === 'heading'" class="safe-md-heading safe-md-h6">
      <SafeMarkdownInlines :inlines="block.inlines" />
    </h6>

    <p v-else-if="block.type === 'paragraph'" class="safe-md-p">
      <SafeMarkdownInlines :inlines="block.inlines" />
    </p>

    <ol v-else-if="block.type === 'list' && block.ordered" class="safe-md-list">
      <li v-for="(item, itemIdx) in block.items" :key="itemIdx">
        <SafeMarkdownInlines :inlines="item" />
      </li>
    </ol>
    <ul v-else-if="block.type === 'list'" class="safe-md-list">
      <li v-for="(item, itemIdx) in block.items" :key="itemIdx">
        <SafeMarkdownInlines :inlines="item" />
      </li>
    </ul>

    <blockquote v-else-if="block.type === 'blockquote'" class="safe-md-quote">
      <SafeMarkdownBlocks
        :blocks="block.blocks"
        :copied-key="copiedKey"
        :depth="(depth ?? 0) + 1"
        @copy="(key, code) => emit('copy', key, code)"
      />
    </blockquote>

    <div v-else-if="block.type === 'code'" class="safe-md-codeblock">
      <div class="safe-md-codehead">
        <span class="safe-md-lang">{{ block.lang || 'text' }}</span>
        <button
          v-if="(depth ?? 0) === 0"
          type="button"
          class="safe-md-copy"
          @click="emit('copy', idx, block.code)"
        >{{ copiedKey === idx ? '已复制' : '复制' }}</button>
      </div>
      <pre class="safe-md-pre"><code>{{ block.code }}</code></pre>
    </div>

    <div v-else-if="block.type === 'table'" class="safe-md-table-wrap">
      <table class="safe-md-table">
        <thead>
          <tr>
            <th
              v-for="(header, hIdx) in block.headers"
              :key="hIdx"
              :style="block.alignments[hIdx] ? { textAlign: block.alignments[hIdx]! } : undefined"
            >
              <SafeMarkdownInlines :inlines="header" />
            </th>
          </tr>
        </thead>
        <tbody>
          <tr v-for="(row, rIdx) in block.rows" :key="rIdx">
            <td
              v-for="(cell, cIdx) in row"
              :key="cIdx"
              :style="block.alignments[cIdx] ? { textAlign: block.alignments[cIdx]! } : undefined"
            >
              <SafeMarkdownInlines :inlines="cell" />
            </td>
          </tr>
        </tbody>
      </table>
    </div>

    <hr v-else-if="block.type === 'hr'" class="safe-md-hr" />
  </template>
</template>
