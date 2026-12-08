<script setup lang="ts">
import { computed, nextTick, onBeforeUnmount, onMounted, ref, watch } from 'vue'
import type { ZbaAgentDirectoryEntry, ZbaClient } from '../../api/zba'
import { errorName } from '../../shared/friendly'
import AppIcon from '../../shared/ui/AppIcon.vue'
import { useModalIsolation } from '../../shared/ui/modal-isolation'
import { toUiError } from '../../shared/ui/ui-error'
import type { ExecutionTargetOption } from './use-agent-session-store'

const props = defineProps<{
  open: boolean
  client: ZbaClient
  executionTargets: readonly ExecutionTargetOption[]
  targetId: string
  cwd: string
  isDraftMode: boolean
  isRunning: boolean
  busy: boolean
}>()

const emit = defineEmits<{
  close: []
  apply: [payload: { targetId: string; cwd: string }]
}>()

interface BreadcrumbSegment {
  label: string
  path: string
}

const dialogRef = ref<HTMLElement | null>(null)
const inputRef = ref<HTMLInputElement | null>(null)

const selectedTargetId = ref(props.targetId || 'local.container')
const manualPath = ref(props.cwd || '')
const filterQuery = ref('')
const probing = ref(false)
const probeError = ref<string | null>(null)
const probeUnsupported = ref(false)

const currentPath = ref('')
const parentPath = ref<string | null>(null)
const suggestedRoots = ref<string[]>([])
const directories = ref<ZbaAgentDirectoryEntry[]>([])

let probeSeq = 0

useModalIsolation(dialogRef, () => props.open)

const lockedByRun = computed(() => props.isRunning && !props.isDraftMode)
const controlsDisabled = computed(() => props.busy || lockedByRun.value)

const filteredDirectories = computed<ZbaAgentDirectoryEntry[]>(() => {
  const q = filterQuery.value.trim().toLowerCase()
  if (!q) return [...directories.value]
  return directories.value.filter(
    (entry) => entry.name.toLowerCase().includes(q) || entry.fullPath.toLowerCase().includes(q)
  )
})

const breadcrumbs = computed<BreadcrumbSegment[]>(() => {
  const raw = currentPath.value.trim()
  if (!raw) return []
  const isWindows = /^[A-Za-z]:/.test(raw) || raw.includes('\\')
  if (isWindows) {
    const normalized = raw.replace(/\//g, '\\')
    const driveMatch = normalized.match(/^([A-Za-z]:\\?)(.*)$/)
    if (!driveMatch) {
      return [{ label: raw, path: raw }]
    }
    const rootLabel = driveMatch[1]!.endsWith('\\') ? driveMatch[1]! : `${driveMatch[1]!}\\`
    const rest = (driveMatch[2] ?? '').split('\\').filter(Boolean)
    const segs: BreadcrumbSegment[] = [{ label: rootLabel, path: rootLabel }]
    let acc = rootLabel
    for (const part of rest) {
      acc = acc.endsWith('\\') ? `${acc}${part}` : `${acc}\\${part}`
      segs.push({ label: part, path: acc })
    }
    return segs
  }
  const parts = raw.split('/').filter(Boolean)
  const segs: BreadcrumbSegment[] = [{ label: '/', path: '/' }]
  let acc = ''
  for (const part of parts) {
    acc = `${acc}/${part}`
    segs.push({ label: part, path: acc })
  }
  return segs
})

async function probeDirectories(targetId: string, path?: string, updateManualInput = false): Promise<void> {
  const seq = ++probeSeq
  probeError.value = null
  probeUnsupported.value = false
  if (typeof props.client.listAgentDirectories !== 'function') {
    probeUnsupported.value = true
    currentPath.value = path ?? ''
    parentPath.value = null
    suggestedRoots.value = []
    directories.value = []
    return
  }

  probing.value = true
  try {
    const resp = await props.client.listAgentDirectories(targetId, path)
    if (seq !== probeSeq || !props.open) return
    currentPath.value = resp.currentPath
    parentPath.value = resp.parentPath ?? null
    suggestedRoots.value = resp.suggestedRoots
    directories.value = resp.directories
    if (updateManualInput && resp.currentPath) {
      manualPath.value = resp.currentPath
    }
    if (!resp.ok) {
      if (resp.errorCode === 'dir_probe_unsupported') {
        probeUnsupported.value = true
      } else if (resp.errorCode) {
        const friendly = errorName(resp.errorCode)
        probeError.value = friendly ?? `目录探测返回错误 (${resp.errorCode})`
      }
    }
  } catch (err) {
    if (seq !== probeSeq || !props.open) return
    const ui = toUiError(err)
    if (ui.code === 'dir_probe_unsupported') {
      probeUnsupported.value = true
    } else {
      probeError.value = errorName(ui.code) ?? ui.message
    }
    directories.value = []
    parentPath.value = null
  } finally {
    if (seq === probeSeq) {
      probing.value = false
    }
  }
}

watch(
  () => props.open,
  async (isOpen) => {
    if (!isOpen) return
    selectedTargetId.value = props.targetId || 'local.container'
    manualPath.value = props.cwd || ''
    filterQuery.value = ''
    await probeDirectories(selectedTargetId.value, manualPath.value.trim() || undefined, false)
    await nextTick()
    inputRef.value?.focus()
  }
)

function handleTargetChange(event: Event): void {
  if (controlsDisabled.value) return
  const nextTarget = (event.target as HTMLSelectElement).value
  selectedTargetId.value = nextTarget
  manualPath.value = ''
  filterQuery.value = ''
  void probeDirectories(nextTarget, undefined, true)
}

function handleDrillTo(path: string): void {
  if (controlsDisabled.value || !path) return
  manualPath.value = path
  filterQuery.value = ''
  void probeDirectories(selectedTargetId.value, path, false)
}

function handleSelectDirect(path: string): void {
  if (controlsDisabled.value) return
  manualPath.value = path
  emit('apply', { targetId: selectedTargetId.value, cwd: path })
}

function handleApplyManual(): void {
  if (controlsDisabled.value) return
  emit('apply', { targetId: selectedTargetId.value, cwd: manualPath.value.trim() })
}

function handleManualEnter(event: KeyboardEvent): void {
  if (event.isComposing || event.keyCode === 229) return
  event.preventDefault()
  handleApplyManual()
}

function onKeydown(event: KeyboardEvent): void {
  if (props.open && event.key === 'Escape') {
    event.preventDefault()
    emit('close')
  }
}

onMounted(() => {
  window.addEventListener('keydown', onKeydown)
})

onBeforeUnmount(() => {
  window.removeEventListener('keydown', onKeydown)
})
</script>

<template>
  <div
    v-if="props.open"
    class="agw-cwd-backdrop"
    data-testid="agent-cwd-picker-backdrop"
    @click.self="emit('close')"
  >
    <div
      ref="dialogRef"
      class="agw-cwd-panel"
      role="dialog"
      aria-modal="true"
      aria-label="选择或输入工作目录"
      data-testid="agent-cwd-picker"
    >
      <header class="agw-cwd-head">
        <div class="agw-cwd-title">
          <AppIcon name="folder-open" :size="15" />
          <span>工作目录选择</span>
          <span class="agw-cwd-node agw-mono">{{ selectedTargetId }}</span>
        </div>
        <button
          type="button"
          class="agw-cwd-close"
          aria-label="关闭目录选择器"
          data-testid="cwd-picker-close"
          @click="emit('close')"
        >
          <AppIcon name="close" :size="15" />
        </button>
      </header>

      <div class="agw-cwd-body">
        <div
          v-if="lockedByRun"
          class="agw-cwd-notice agw-cwd-notice--warn"
          role="alert"
          data-testid="cwd-running-lock-notice"
        >
          会话运行中禁止切换节点/目录以防执行漂移。请等待本轮结束或先停止运行。
        </div>

        <p class="agw-cwd-hint">
          可直接输入或粘贴路径，或在下方点选环境自检测目录（仅枚举目录名，已过滤私密目录）。
        </p>

        <div class="agw-cwd-row-group">
          <label class="agw-cwd-label" for="cwdTargetSelect">执行节点</label>
          <select
            id="cwdTargetSelect"
            :value="selectedTargetId"
            :disabled="controlsDisabled"
            class="agw-cwd-select"
            data-testid="cwd-picker-target"
            @change="handleTargetChange"
          >
            <option
              v-for="target in props.executionTargets"
              :key="target.targetId"
              :value="target.targetId"
            >
              {{ target.label }}
            </option>
          </select>
        </div>

        <div class="agw-cwd-input-group">
          <input
            ref="inputRef"
            v-model="manualPath"
            type="text"
            :disabled="controlsDisabled"
            aria-label="手动输入工作目录路径"
            placeholder="输入或粘贴目标目录路径（如 /workspace/repo 或 E:\bot）"
            class="agw-cwd-input agw-mono"
            data-testid="cwd-picker-input"
            @keydown.enter="handleManualEnter"
          />
          <button
            type="button"
            class="agw-cwd-inline-btn"
            :disabled="controlsDisabled || !parentPath"
            aria-label="返回上级目录"
            title="返回上级目录"
            data-testid="cwd-parent-btn"
            @click="parentPath && handleDrillTo(parentPath)"
          >
            <span class="agw-mono">.. 上级</span>
          </button>
          <button
            type="button"
            class="agw-cwd-inline-btn agw-cwd-inline-btn--accent"
            :disabled="controlsDisabled"
            data-testid="cwd-picker-apply-manual"
            @click="handleApplyManual"
          >
            直接使用手动路径
          </button>
        </div>

        <div
          v-if="probeUnsupported"
          class="agw-cwd-notice"
          role="status"
          data-testid="cwd-probe-fallback-notice"
        >
          当前远端执行节点暂不支持目录自检（<code>dir_probe_unsupported</code>），请直接使用上方输入框填写工作目录路径。
        </div>

        <div
          v-if="probeError"
          class="agw-cwd-notice agw-cwd-notice--bad"
          role="alert"
          data-testid="cwd-probe-error-notice"
        >
          {{ probeError }}
        </div>

        <div v-if="suggestedRoots.length > 0" class="agw-cwd-section">
          <div class="agw-cwd-subhead">自检测常用目录</div>
          <div class="agw-cwd-chips" data-testid="cwd-suggested-roots">
            <button
              v-for="root in suggestedRoots"
              :key="root"
              type="button"
              class="agw-cwd-chip agw-mono"
              :class="{ 'is-active': currentPath === root || manualPath.trim() === root }"
              :disabled="controlsDisabled"
              @click="handleDrillTo(root)"
            >
              {{ root }}
            </button>
          </div>
        </div>

        <div v-if="breadcrumbs.length > 0" class="agw-cwd-breadcrumbs" data-testid="cwd-breadcrumbs">
          <template v-for="(seg, idx) in breadcrumbs" :key="seg.path">
            <span v-if="idx > 0" class="agw-cwd-sep">/</span>
            <button
              type="button"
              class="agw-cwd-crumb agw-mono"
              :disabled="controlsDisabled"
              @click="handleDrillTo(seg.path)"
            >
              {{ seg.label }}
            </button>
          </template>
        </div>

        <div v-if="!probeUnsupported" class="agw-cwd-section">
          <div class="agw-cwd-subhead-row">
            <span>子目录列表</span>
            <input
              v-model="filterQuery"
              type="search"
              :disabled="controlsDisabled"
              aria-label="筛选子目录"
              placeholder="输入关键字快速筛选…"
              class="agw-cwd-filter"
              data-testid="cwd-picker-filter"
            />
          </div>

          <div class="agw-cwd-dir-list" data-testid="cwd-dir-list">
            <div v-if="probing" class="agw-cwd-empty">正在探测目录…</div>
            <div v-else-if="filteredDirectories.length === 0" class="agw-cwd-empty">
              {{ filterQuery.trim() ? '无匹配子目录，可直接应用上方手动路径。' : '当前目录无可见子目录。' }}
            </div>
            <div
              v-for="dir in filteredDirectories"
              :key="dir.fullPath"
              class="agw-cwd-dir-row"
              :data-testid="`cwd-dir-entry-${dir.name}`"
            >
              <button
                type="button"
                class="agw-cwd-dir-main"
                :disabled="controlsDisabled"
                @click="handleDrillTo(dir.fullPath)"
              >
                <AppIcon name="folder" :size="14" />
                <span class="agw-cwd-dir-name agw-mono">{{ dir.name }}</span>
                <span v-if="dir.hasWorkspaceMarker" class="agw-cwd-marker">工作区</span>
              </button>
              <button
                type="button"
                class="agw-cwd-dir-pick"
                :disabled="controlsDisabled"
                :aria-label="`选定目录 ${dir.fullPath}`"
                title="直接使用该目录"
                :data-testid="`cwd-dir-select-${dir.name}`"
                @click="handleSelectDirect(dir.fullPath)"
              >
                <AppIcon name="check" :size="13" />
              </button>
            </div>
          </div>
        </div>
      </div>

      <footer class="agw-cwd-foot">
        <button
          type="button"
          class="agw-cwd-foot-btn"
          data-testid="cwd-picker-cancel"
          @click="emit('close')"
        >
          取消
        </button>
        <button
          type="button"
          class="agw-cwd-foot-btn agw-cwd-foot-btn--primary"
          :disabled="controlsDisabled"
          data-testid="cwd-picker-confirm"
          @click="handleApplyManual"
        >
          应用当前目录
        </button>
      </footer>
    </div>
  </div>
</template>

<style scoped>
.agw-cwd-backdrop {
  position: fixed;
  inset: 0;
  z-index: 60;
  background: rgba(13, 14, 20, 0.45);
  display: flex;
  align-items: center;
  justify-content: center;
  padding: 18px;
}

.agw-cwd-panel {
  width: min(640px, 100%);
  max-height: 84dvh;
  background: var(--bg);
  color: var(--text);
  border: 1px solid var(--border);
  border-radius: 0;
  display: flex;
  flex-direction: column;
  overflow: hidden;
}

.agw-cwd-head {
  height: 40px;
  flex: 0 0 40px;
  display: flex;
  align-items: stretch;
  justify-content: space-between;
  border-bottom: 1px solid var(--border);
  background: var(--surface);
}

.agw-cwd-title {
  display: flex;
  align-items: center;
  gap: 8px;
  padding: 0 14px;
  font-size: 13px;
  font-weight: 700;
  min-width: 0;
}

.agw-cwd-node {
  padding: 1px 6px;
  background: var(--code-bg);
  font-size: 11.5px;
  font-weight: 500;
  color: var(--text-muted);
}

.agw-cwd-close {
  width: 40px;
  flex: 0 0 40px;
  border: 0;
  border-left: 1px solid var(--border);
  border-radius: 0;
  background: transparent;
  color: var(--text-muted);
  display: inline-flex;
  align-items: center;
  justify-content: center;
  transition: background-color var(--duration-fast) var(--ease-out), color var(--duration-fast) var(--ease-out);
}

.agw-cwd-body {
  padding: 14px;
  overflow-y: auto;
  display: flex;
  flex-direction: column;
  gap: 10px;
}

.agw-cwd-hint {
  margin: 0;
  font-size: 12px;
  color: var(--text-muted);
  line-height: 1.5;
}

.agw-cwd-notice {
  padding: 8px 10px;
  border: 1px solid var(--border);
  border-left: 3px solid var(--primary);
  background: var(--surface);
  font-size: 12px;
  color: var(--text);
}

.agw-cwd-notice--warn {
  border-left-color: var(--warn-line);
  background: var(--warn-bg);
  color: var(--warn-text);
  font-weight: 600;
}

.agw-cwd-notice--bad {
  border-left-color: var(--signal-red);
  background: var(--bad-bg);
  color: var(--bad-text);
}

.agw-cwd-row-group {
  display: flex;
  align-items: center;
  gap: 10px;
}

.agw-cwd-label {
  flex: none;
  font-size: 12px;
  font-weight: 600;
  color: var(--text-muted);
}

.agw-cwd-select {
  flex: 1 1 auto;
  min-width: 0;
  height: 32px;
  padding: 0 10px;
  border: 1px solid var(--border);
  border-radius: 0;
  background: var(--surface);
  color: var(--text);
  font-size: 12.5px;
}

.agw-cwd-input-group {
  display: flex;
  align-items: stretch;
  border: 1px solid var(--border);
  background: var(--surface);
  min-height: 36px;
}

.agw-cwd-input {
  flex: 1 1 auto;
  min-width: 0;
  padding: 0 10px;
  border: 0;
  background: transparent;
  color: var(--text);
  font-size: 12.5px;
}

.agw-cwd-input:focus {
  outline: 2px solid var(--primary);
  outline-offset: -2px;
}

.agw-cwd-inline-btn {
  flex: none;
  padding: 0 10px;
  border: 0;
  border-left: 1px solid var(--border);
  border-radius: 0;
  background: transparent;
  color: var(--text-muted);
  font-size: 12px;
  white-space: nowrap;
  transition: background-color var(--duration-fast) var(--ease-out), color var(--duration-fast) var(--ease-out);
}

.agw-cwd-inline-btn--accent {
  color: var(--primary);
  font-weight: 600;
}

.agw-cwd-section {
  display: flex;
  flex-direction: column;
  gap: 6px;
}

.agw-cwd-subhead {
  font-size: 11px;
  font-weight: 700;
  color: var(--text-muted);
}

.agw-cwd-subhead-row {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 10px;
  font-size: 11px;
  font-weight: 700;
  color: var(--text-muted);
}

.agw-cwd-filter {
  width: min(240px, 60%);
  height: 26px;
  padding: 0 8px;
  border: 1px solid var(--border);
  border-radius: 0;
  background: var(--surface);
  color: var(--text);
  font-size: 12px;
  font-weight: 400;
}

.agw-cwd-chips {
  display: flex;
  flex-wrap: wrap;
  gap: 6px;
}

.agw-cwd-chip {
  padding: 4px 8px;
  border: 1px solid var(--border);
  border-radius: 0;
  background: var(--surface);
  color: var(--text-muted);
  font-size: 11.5px;
  transition: background-color var(--duration-fast) var(--ease-out), color var(--duration-fast) var(--ease-out);
}

.agw-cwd-chip.is-active {
  background: var(--accent-wash);
  border-color: var(--primary);
  color: var(--accent-deep);
}

.agw-cwd-breadcrumbs {
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  gap: 4px;
  padding: 5px 8px;
  border: 1px solid var(--border-subtle);
  background: var(--surface);
  font-size: 12px;
}

.agw-cwd-sep {
  color: var(--text-soft);
}

.agw-cwd-crumb {
  padding: 1px 4px;
  border: 0;
  border-radius: 0;
  background: transparent;
  color: var(--text-muted);
}

.agw-cwd-dir-list {
  border: 1px solid var(--border);
  max-height: 210px;
  overflow-y: auto;
  display: flex;
  flex-direction: column;
  background: var(--bg);
}

.agw-cwd-empty {
  padding: 14px 12px;
  font-size: 12px;
  color: var(--text-muted);
  text-align: center;
}

.agw-cwd-dir-row {
  display: flex;
  align-items: stretch;
  border-bottom: 1px solid var(--border-subtle);
}

.agw-cwd-dir-row:last-child {
  border-bottom: 0;
}

.agw-cwd-dir-main {
  flex: 1 1 auto;
  min-width: 0;
  padding: 7px 10px;
  border: 0;
  border-radius: 0;
  background: transparent;
  color: var(--text);
  display: flex;
  align-items: center;
  gap: 8px;
  text-align: left;
  font-size: 12px;
  transition: background-color var(--duration-fast) var(--ease-out);
}

.agw-cwd-dir-name {
  min-width: 0;
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}

.agw-cwd-marker {
  flex: none;
  padding: 1px 5px;
  background: var(--signal-teal-bg);
  color: var(--signal-teal);
  font-size: 10.5px;
  font-weight: 600;
}

.agw-cwd-dir-pick {
  flex: 0 0 34px;
  border: 0;
  border-left: 1px solid var(--border-subtle);
  border-radius: 0;
  background: transparent;
  color: var(--text-muted);
  display: inline-flex;
  align-items: center;
  justify-content: center;
  transition: background-color var(--duration-fast) var(--ease-out), color var(--duration-fast) var(--ease-out);
}

.agw-cwd-foot {
  height: 40px;
  flex: 0 0 40px;
  display: flex;
  align-items: stretch;
  justify-content: flex-end;
  border-top: 1px solid var(--border);
  background: var(--surface);
}

.agw-cwd-foot-btn {
  padding: 0 16px;
  border: 0;
  border-left: 1px solid var(--border);
  border-radius: 0;
  background: transparent;
  color: var(--text);
  font-size: 12.5px;
  font-weight: 600;
  transition: background-color var(--duration-fast) var(--ease-out);
}

.agw-cwd-foot-btn--primary {
  background: var(--primary);
  color: var(--on-primary);
}

.agw-mono {
  font-family: var(--font-mono);
  font-variant-numeric: tabular-nums;
}

@media (hover: hover) and (pointer: fine) {
  .agw-cwd-close:hover:not(:disabled),
  .agw-cwd-inline-btn:hover:not(:disabled),
  .agw-cwd-chip:hover:not(:disabled),
  .agw-cwd-crumb:hover:not(:disabled),
  .agw-cwd-dir-main:hover:not(:disabled),
  .agw-cwd-dir-pick:hover:not(:disabled),
  .agw-cwd-foot-btn:hover:not(:disabled) {
    background: var(--surface-hover);
    color: var(--text);
  }

  .agw-cwd-foot-btn--primary:hover:not(:disabled) {
    background: var(--primary-hover);
    color: var(--on-primary);
  }
}

@media (max-width: 640px) {
  .agw-cwd-input-group {
    flex-wrap: wrap;
  }

  .agw-cwd-input {
    flex: 1 1 100%;
    min-height: 36px;
    border-bottom: 1px solid var(--border-subtle);
  }

  .agw-cwd-inline-btn {
    flex: 1 1 0;
    min-height: 34px;
    border-left: 0;
  }

  .agw-cwd-inline-btn + .agw-cwd-inline-btn {
    border-left: 1px solid var(--border);
  }
}
</style>
