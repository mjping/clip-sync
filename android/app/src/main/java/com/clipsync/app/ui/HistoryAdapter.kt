package com.clipsync.app.ui

import android.view.LayoutInflater
import android.view.ViewGroup
import androidx.recyclerview.widget.DiffUtil
import androidx.recyclerview.widget.ListAdapter
import androidx.recyclerview.widget.RecyclerView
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
        holder.binding.apply {
            tvDirection.text = if (item.isIncoming) "收" else "发"
            tvKind.text = if (item.kind == ProtocolConstants.KIND_IMAGE) "图片" else "文本"
            tvSenderTime.text = "${item.senderName} · ${timeFmt.format(Date(item.timeMillis))}"
            tvTransportStatus.text = "${item.transportLabel} · ${item.statusLabel}"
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
