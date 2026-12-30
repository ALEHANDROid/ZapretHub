package io.github.alehandroid.zaprethub.ui

import android.content.Intent
import android.content.pm.ApplicationInfo
import android.graphics.drawable.Drawable
import android.os.Bundle
import android.text.Editable
import android.text.TextWatcher
import android.view.LayoutInflater
import android.view.ViewGroup
import android.widget.Toast
import androidx.appcompat.app.AppCompatActivity
import androidx.core.content.ContextCompat
import androidx.lifecycle.lifecycleScope
import androidx.recyclerview.widget.LinearLayoutManager
import androidx.recyclerview.widget.RecyclerView
import io.github.alehandroid.zaprethub.core.AppPreferences
import io.github.alehandroid.zaprethub.core.BypassConfig
import io.github.alehandroid.zaprethub.core.RoutingMode
import io.github.alehandroid.zaprethub.databinding.ActivityAppSelectorBinding
import io.github.alehandroid.zaprethub.databinding.ItemAppRowBinding
import io.github.alehandroid.zaprethub.vpn.VpnRunState
import io.github.alehandroid.zaprethub.vpn.ZapretVpnService
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext

class AppSelectorActivity : AppCompatActivity() {

    private data class AppEntry(
        val label: String,
        val packageName: String,
        val icon: Drawable,
        val isKnownGame: Boolean,
        val isRuDefault: Boolean
    )

    private lateinit var binding: ActivityAppSelectorBinding
    private lateinit var prefs: AppPreferences
    private var allApps: List<AppEntry> = emptyList()
    private var filteredApps: List<AppEntry> = emptyList()
    private val checkedSet = mutableSetOf<String>()
    private lateinit var adapter: AppListAdapter

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        binding = ActivityAppSelectorBinding.inflate(layoutInflater)
        setContentView(binding.root)

        prefs = AppPreferences(this)
        val isSelectedMode = prefs.routingMode == RoutingMode.SELECTED_ONLY
        binding.txtAppsModeHint.text = if (isSelectedMode) {
            "Режим «Только выбранные»: отмеченные приложения пойдут через ZapretHub (SmartDNS / WARP / sing-box / DPI)."
        } else {
            "Режим «Все кроме исключений»: отмеченные приложения пойдут НАПРЯМУЮ мимо VPN."
        }
        checkedSet.addAll(if (isSelectedMode) prefs.selectedPackages else prefs.excludedPackages)

        adapter = AppListAdapter()
        binding.recyclerApps.layoutManager = LinearLayoutManager(this)
        binding.recyclerApps.adapter = adapter

        binding.btnBackApps.setOnClickListener { finish() }
        binding.btnQuickGames.setOnClickListener {
            if (isSelectedMode) {
                checkedSet.addAll(BypassConfig.KNOWN_GAME_PACKAGES)
            } else {
                checkedSet.removeAll(BypassConfig.KNOWN_GAME_PACKAGES)
            }
            adapter.notifyDataSetChanged()
            Toast.makeText(
                this,
                if (isSelectedMode) "Все игры из каталога добавлены" else "Все игры убраны из исключений",
                Toast.LENGTH_SHORT
            ).show()
        }
        binding.btnQuickRu.setOnClickListener {
            if (isSelectedMode) {
                checkedSet.removeAll(BypassConfig.DEFAULT_EXCLUDED_RU_PACKAGES)
            } else {
                checkedSet.addAll(BypassConfig.DEFAULT_EXCLUDED_RU_PACKAGES)
            }
            adapter.notifyDataSetChanged()
            Toast.makeText(
                this,
                if (isSelectedMode) "Банки РФ исключены из выбранных" else "Банки РФ и Госуслуги добавлены в исключения",
                Toast.LENGTH_SHORT
            ).show()
        }
        binding.btnSaveApps.setOnClickListener {
            if (isSelectedMode) {
                prefs.selectedPackages = checkedSet.toSet()
            } else {
                prefs.excludedPackages = checkedSet.toSet()
            }
            if (ZapretVpnService.status.value.state == VpnRunState.RUNNING) {
                val restart = Intent(this, ZapretVpnService::class.java).apply {
                    action = ZapretVpnService.ACTION_RESTART
                }
                ContextCompat.startForegroundService(this, restart)
            }
            Toast.makeText(this, "Список приложений сохранён", Toast.LENGTH_SHORT).show()
            finish()
        }

        binding.edtSearch.addTextChangedListener(object : TextWatcher {
            override fun beforeTextChanged(s: CharSequence?, start: Int, count: Int, after: Int) {}
            override fun onTextChanged(s: CharSequence?, start: Int, before: Int, count: Int) {
                applyFilter(s?.toString().orEmpty())
            }
            override fun afterTextChanged(s: Editable?) {}
        })

        loadInstalledApps()
    }

    private fun loadInstalledApps() {
        lifecycleScope.launch {
            val loaded = withContext(Dispatchers.IO) {
                val pm = packageManager
                pm.getInstalledApplications(0)
                    .filter { info ->
                        info.packageName != packageName &&
                            (pm.getLaunchIntentForPackage(info.packageName) != null ||
                                (info.flags and ApplicationInfo.FLAG_SYSTEM) == 0 ||
                                info.packageName in BypassConfig.KNOWN_GAME_PACKAGES)
                    }
                    .map { info ->
                        AppEntry(
                            label = pm.getApplicationLabel(info).toString(),
                            packageName = info.packageName,
                            icon = pm.getApplicationIcon(info),
                            isKnownGame = info.packageName in BypassConfig.KNOWN_GAME_PACKAGES,
                            isRuDefault = info.packageName in BypassConfig.DEFAULT_EXCLUDED_RU_PACKAGES
                        )
                    }
                    .sortedWith(
                        compareByDescending<AppEntry> { it.isKnownGame }
                            .thenByDescending { it.packageName in checkedSet }
                            .thenBy { it.label.lowercase() }
                    )
            }
            allApps = loaded
            applyFilter(binding.edtSearch.text?.toString().orEmpty())
        }
    }

    private fun applyFilter(query: String) {
        val q = query.trim().lowercase()
        filteredApps = if (q.isEmpty()) {
            allApps
        } else {
            allApps.filter {
                it.label.lowercase().contains(q) || it.packageName.lowercase().contains(q)
            }
        }
        adapter.notifyDataSetChanged()
    }

    private inner class AppListAdapter : RecyclerView.Adapter<AppListAdapter.VH>() {
        inner class VH(val b: ItemAppRowBinding) : RecyclerView.ViewHolder(b.root)

        override fun onCreateViewHolder(parent: ViewGroup, viewType: Int): VH {
            val b = ItemAppRowBinding.inflate(LayoutInflater.from(parent.context), parent, false)
            return VH(b)
        }

        override fun getItemCount(): Int = filteredApps.size

        override fun onBindViewHolder(holder: VH, position: Int) {
            val item = filteredApps[position]
            holder.b.imgAppIcon.setImageDrawable(item.icon)
            holder.b.txtAppName.text = if (item.isKnownGame) "🎮 ${item.label}" else item.label
            holder.b.txtAppPackage.text = item.packageName
            holder.b.chkApp.setOnCheckedChangeListener(null)
            holder.b.chkApp.isChecked = item.packageName in checkedSet
            holder.b.chkApp.setOnCheckedChangeListener { _, isChecked ->
                if (isChecked) checkedSet.add(item.packageName) else checkedSet.remove(item.packageName)
            }
            holder.b.root.setOnClickListener {
                holder.b.chkApp.isChecked = !holder.b.chkApp.isChecked
            }
        }
    }
}
