package com.clipsync.app.ui

import android.content.res.ColorStateList
import android.view.LayoutInflater
import android.view.View
import android.view.ViewGroup
import androidx.core.content.ContextCompat
import androidx.recyclerview.widget.DiffUtil
import androidx.recyclerview.widget.ListAdapter
import androidx.recyclerview.widget.RecyclerView
import com.clipsync.app.R
import com.clipsync.app.databinding.ItemLobbyRoomBinding
import com.clipsync.app.transport.LobbyRoomItem

/**
 * 房间大厅列表适配器，聚合展示局域网与中转站公开房间。
 */
class LobbyRoomAdapter(
    private val onActionClick: (LobbyRoomItem) -> Unit
) : ListAdapter<LobbyRoomItem, LobbyRoomAdapter.VH>(Diff) {

    var actionsEnabled: Boolean = true
        set(value) {
            if (field == value) return
            field = value
            notifyDataSetChanged()
        }

    override fun onCreateViewHolder(parent: ViewGroup, viewType: Int): VH {
        val binding = ItemLobbyRoomBinding.inflate(LayoutInflater.from(parent.context), parent, false)
        return VH(binding)
    }

    override fun onBindViewHolder(holder: VH, position: Int) {
        val item = getItem(position)
        val ctx = holder.itemView.context
        holder.binding.apply {
            tvLobbyRoomName.text = item.roomName
            tvLobbyRoomSource.text = item.sourceBadgeText
            tvLobbyRoomSubtitle.text = item.subtitleText

            val (srcBgRes, srcFgRes) = if (item.hasLan) {
                R.color.accent_emerald_soft to R.color.accent_emerald_text
            } else {
                R.color.blue_soft to R.color.blue_text
            }
            tvLobbyRoomSource.backgroundTintList = ColorStateList.valueOf(ContextCompat.getColor(ctx, srcBgRes))
            tvLobbyRoomSource.setTextColor(ContextCompat.getColor(ctx, srcFgRes))

            if (item.isCurrentRoom) {
                cardLobbyRoom.setCardBackgroundColor(ContextCompat.getColor(ctx, R.color.surface_card))
                cardLobbyRoom.strokeColor = 0xFFA7F3D0.toInt()
            } else {
                cardLobbyRoom.setCardBackgroundColor(ContextCompat.getColor(ctx, R.color.canvas_bg))
                cardLobbyRoom.strokeColor = ContextCompat.getColor(ctx, R.color.border_subtle)
            }

            when {
                item.canDirectConnectLan -> {
                    tvLobbyRoomCurrentBadge.visibility = View.GONE
                    btnLobbyRoomAction.visibility = View.VISIBLE
                    btnLobbyRoomAction.text = "直连"
                    btnLobbyRoomAction.isEnabled = actionsEnabled
                    btnLobbyRoomAction.alpha = if (actionsEnabled) 1f else 0.45f
                    btnLobbyRoomAction.setOnClickListener { if (actionsEnabled) onActionClick(item) }
                }
                item.isCurrentRoom -> {
                    tvLobbyRoomCurrentBadge.visibility = View.VISIBLE
                    btnLobbyRoomAction.visibility = View.GONE
                    btnLobbyRoomAction.setOnClickListener(null)
                }
                else -> {
                    tvLobbyRoomCurrentBadge.visibility = View.GONE
                    btnLobbyRoomAction.visibility = View.VISIBLE
                    btnLobbyRoomAction.text = if (item.isRememberedRoom) "直接进入" else "输入密码"
                    btnLobbyRoomAction.isEnabled = actionsEnabled
                    btnLobbyRoomAction.alpha = if (actionsEnabled) 1f else 0.45f
                    btnLobbyRoomAction.setOnClickListener { if (actionsEnabled) onActionClick(item) }
                }
            }
        }
    }

    class VH(val binding: ItemLobbyRoomBinding) : RecyclerView.ViewHolder(binding.root)

    private object Diff : DiffUtil.ItemCallback<LobbyRoomItem>() {
        override fun areItemsTheSame(oldItem: LobbyRoomItem, newItem: LobbyRoomItem) = oldItem.roomKey == newItem.roomKey
        override fun areContentsTheSame(oldItem: LobbyRoomItem, newItem: LobbyRoomItem) = oldItem == newItem
    }
}
