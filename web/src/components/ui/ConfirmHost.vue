<script setup lang="ts">
import type { ConfirmState } from '../../lib/confirm'
import ConfirmDialog from './ConfirmDialog.vue'

defineProps<{ confirmation: ConfirmState | null }>()
const emit = defineEmits<{ resolve: [confirmed: boolean] }>()
</script>

<template>
  <ConfirmDialog :open="confirmation !== null" :title="confirmation?.title ?? ''"
    :message="confirmation?.message ?? ''" :confirm-label="confirmation?.actionLabel ?? '确认'"
    :tone="confirmation?.tone ?? 'default'" :confirm-disabled="confirmation?.confirmDisabled ?? false"
    @cancel="emit('resolve', false)" @confirm="emit('resolve', true)" />
</template>
