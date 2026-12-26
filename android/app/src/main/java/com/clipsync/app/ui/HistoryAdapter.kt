package com.clipsync.app.ui

import android.content.res.ColorStateList
import android.view.LayoutInflater
import android.view.ViewGroup
import androidx.core.content.ContextCompat
import androidx.recyclerview.widget.DiffUtil
import androidx.recyclerview.widget.ListAdapter
import androidx.recyclerview.widget.RecyclerView
import com.clipsync.app.R
import com.clipsync.app.data.SyncHistoryItem
import com.clipsync.app.databinding.ItemHistoryBinding
import com.clipsync.app.protocol.ProtocolConstants
import java.text.SimpleDateFormat
import java.util.Date
import java.util.Locale

class HistoryAdapter(
    private val onClick: (SyncHistoryItem) -> Unit
) : ListAdapter<SyncHistoryItem, HistoryAdapter.VH>(Diff) {

    private val timeFmt = SimpleDateFormat("HH:mm:ss", Locale.getDefault())

    override fun onCreateViewHolder(parent: ViewGroup, viewType: Int): VH {
        val binding = ItemHistoryBinding.inflate(LayoutInflater.from(parent.context), parent, false)
        return VH(binding)
    }

    override fun onBindViewHolder(holder: VH, position: Int) {
        val item = getItem(position)
        val ctx = holder.itemView.context
        holder.binding.apply {
            val dirBg = ContextCompat.getColor(ctx, if (item.isIncoming) R.color.blue_soft else R.color.accent_emerald_soft)
            val dirFg = ContextCompat.getColor(ctx, if (item.isIncoming) R.color.blue_text else R.color.accent_emerald_text)
            tvDirection.text = if (item.isIncoming) "收" else "发"
            tvDirection.backgroundTintList = ColorStateList.valueOf(dirBg)
            tvDirection.setTextColor(dirFg)

            val isImage = item.kind == ProtocolConstants.KIND_IMAGE
            val kindBg = ContextCompat.getColor(ctx, if (isImage) R.color.violet_soft else R.color.slate_soft)
            val kindFg = ContextCompat.getColor(ctx, if (isImage) R.color.violet_text else R.color.slate_text)
            tvKind.text = if (isImage) "图片" else "文本"
            tvKind.backgroundTintList = ColorStateList.valueOf(kindBg)
            tvKind.setTextColor(kindFg)

            tvSenderTime.text = "${item.senderName} · ${timeFmt.format(Date(item.timeMillis))}"

            val statusBg = ContextCompat.getColor(ctx, if (item.isError) R.color.rose_soft else R.color.canvas_bg)
            val statusFg = ContextCompat.getColor(ctx, if (item.isError) R.color.rose_text else R.color.slate_text)
            tvTransportStatus.text = "${item.transportLabel} · ${item.statusLabel}"
            tvTransportStatus.backgroundTintList = ColorStateList.valueOf(statusBg)
            tvTransportStatus.setTextColor(statusFg)

            tvPreview.text = item.previewText
            root.setOnClickListener { onClick(item) }
        }
    }

    class VH(val binding: ItemHistoryBinding) : RecyclerView.ViewHolder(binding.root)

    private object Diff : DiffUtil.ItemCallback<SyncHistoryItem>() {
        override fun areItemsTheSame(oldItem: SyncHistoryItem, newItem: SyncHistoryItem) = oldItem.eventId == newItem.eventId
        override fun areContentsTheSame(oldItem: SyncHistoryItem, newItem: SyncHistoryItem) = oldItem == newItem
    }
}
