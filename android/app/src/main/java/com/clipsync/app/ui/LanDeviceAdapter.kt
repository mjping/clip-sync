package com.clipsync.app.ui

import android.content.res.ColorStateList
import android.view.LayoutInflater
import android.view.ViewGroup
import androidx.core.content.ContextCompat
import androidx.recyclerview.widget.DiffUtil
import androidx.recyclerview.widget.ListAdapter
import androidx.recyclerview.widget.RecyclerView
import com.clipsync.app.R
import com.clipsync.app.databinding.ItemLanDeviceBinding
import com.clipsync.app.protocol.ProtocolConstants
import com.clipsync.app.transport.ScannedLanDevice

class LanDeviceAdapter(
    private val onActionClick: (ScannedLanDevice) -> Unit
) : ListAdapter<ScannedLanDevice, LanDeviceAdapter.VH>(Diff) {

    override fun onCreateViewHolder(parent: ViewGroup, viewType: Int): VH {
        val binding = ItemLanDeviceBinding.inflate(LayoutInflater.from(parent.context), parent, false)
        return VH(binding)
    }

    override fun onBindViewHolder(holder: VH, position: Int) {
        val item = getItem(position)
        val ctx = holder.itemView.context
        holder.binding.apply {
            tvLanDeviceName.text = item.deviceName
            val platformLabel = if (item.platform.equals(ProtocolConstants.PLATFORM_ANDROID, true)) "Android" else "Windows"
            tvLanDeviceEndpoint.text = "$platformLabel · ${item.endpoint}"

            when {
                item.isConnected -> {
                    cardLanDevice.setCardBackgroundColor(ContextCompat.getColor(ctx, R.color.surface_card))
                    cardLanDevice.strokeColor = 0xFFA7F3D0.toInt()
                    tvLanDeviceBadge.text = "已连接"
                    tvLanDeviceBadge.backgroundTintList = ColorStateList.valueOf(ContextCompat.getColor(ctx, R.color.accent_emerald_soft))
                    tvLanDeviceBadge.setTextColor(ContextCompat.getColor(ctx, R.color.accent_emerald_text))
                    btnLanDeviceAction.text = "断开"
                    btnLanDeviceAction.backgroundTintList = ColorStateList.valueOf(ContextCompat.getColor(ctx, R.color.rose_soft))
                    btnLanDeviceAction.setTextColor(ContextCompat.getColor(ctx, R.color.rose_text))
                }
                item.isSameGroup -> {
                    cardLanDevice.setCardBackgroundColor(ContextCompat.getColor(ctx, R.color.canvas_bg))
                    cardLanDevice.strokeColor = ContextCompat.getColor(ctx, R.color.border_subtle)
                    tvLanDeviceBadge.text = "同组可直连"
                    tvLanDeviceBadge.backgroundTintList = ColorStateList.valueOf(ContextCompat.getColor(ctx, R.color.blue_soft))
                    tvLanDeviceBadge.setTextColor(ContextCompat.getColor(ctx, R.color.blue_text))
                    btnLanDeviceAction.text = "连接"
                    btnLanDeviceAction.backgroundTintList = ColorStateList.valueOf(ContextCompat.getColor(ctx, R.color.accent_emerald))
                    btnLanDeviceAction.setTextColor(0xFFFFFFFF.toInt())
                }
                else -> {
                    cardLanDevice.setCardBackgroundColor(ContextCompat.getColor(ctx, R.color.canvas_bg))
                    cardLanDevice.strokeColor = ContextCompat.getColor(ctx, R.color.border_subtle)
                    tvLanDeviceBadge.text = "未配对"
                    tvLanDeviceBadge.backgroundTintList = ColorStateList.valueOf(ContextCompat.getColor(ctx, R.color.slate_soft))
                    tvLanDeviceBadge.setTextColor(ContextCompat.getColor(ctx, R.color.slate_text))
                    btnLanDeviceAction.text = "配对连接"
                    btnLanDeviceAction.backgroundTintList = ColorStateList.valueOf(ContextCompat.getColor(ctx, R.color.accent_emerald))
                    btnLanDeviceAction.setTextColor(0xFFFFFFFF.toInt())
                }
            }

            btnLanDeviceAction.setOnClickListener { onActionClick(item) }
        }
    }

    class VH(val binding: ItemLanDeviceBinding) : RecyclerView.ViewHolder(binding.root)

    private object Diff : DiffUtil.ItemCallback<ScannedLanDevice>() {
        override fun areItemsTheSame(oldItem: ScannedLanDevice, newItem: ScannedLanDevice) = oldItem.deviceId == newItem.deviceId
        override fun areContentsTheSame(oldItem: ScannedLanDevice, newItem: ScannedLanDevice) = oldItem == newItem
    }
}
