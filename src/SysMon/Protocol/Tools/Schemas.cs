namespace SysMon.Protocol.Tools;

/// <summary>
/// Hand-written JSON schemas (no reflection, AOT-safe). They are written with single quotes for readability and
/// converted once; none of the descriptions contain an apostrophe. Every one is parsed by a test.
/// </summary>
internal static class Schemas
{
    private static string Q(string singleQuoted) => singleQuoted.Replace('\'', '"');

    public static readonly string NoArgs = Q("{'type':'object','properties':{},'additionalProperties':false}");

    public static readonly string TopInput = Q(
        "{'type':'object','properties':{'n':{'type':'integer','description':'How many processes to return (clamped to 1..50).','default':10,'minimum':1,'maximum':50}},'additionalProperties':false}");

    public static readonly string PeaksInput = Q(
        "{'type':'object','properties':{'window_s':{'type':'integer','description':'Look-back window in seconds (clamped to 1..3600).','default':300,'minimum':1,'maximum':3600}},'additionalProperties':false}");

    private const string Status = "{'type':'string','enum':['ok','warn','critical']}";

    private const string Memory =
        "{'type':'object','properties':{'ram_total_mib':{'type':'integer'},'ram_available_mib':{'type':'integer'},'ram_available_pct':{'type':'number'},'swap_total_mib':{'type':'integer'},'swap_free_mib':{'type':'integer'},'swap_free_pct':{'type':['number','null']}},'required':['ram_total_mib','ram_available_mib','ram_available_pct','swap_total_mib','swap_free_mib','swap_free_pct']}";

    private const string PsiLine =
        "{'type':['object','null'],'properties':{'avg10':{'type':'number'},'avg60':{'type':'number'},'avg300':{'type':'number'},'total_us':{'type':'integer'}},'required':['avg10','avg60','avg300','total_us']}";

    private const string PsiResource =
        "{'type':'object','properties':{'some':" + PsiLine + ",'full':" + PsiLine + "},'required':['some','full']}";

    private const string PsiResourceOrNull = "{'anyOf':[" + PsiResource + ",{'type':'null'}]}";

    private const string MemoryOrNull = "{'anyOf':[" + Memory + ",{'type':'null'}]}";

    private const string WatchedNum = "{'type':['number','null']}";

    private const string WatchedPsi =
        "{'type':['object','null'],'properties':{'some_avg10':{'type':['number','null']},'full_avg10':{'type':['number','null']}},'required':['some_avg10','full_avg10']}";

    private const string WatchedEventsSchema =
        "{'type':['object','null'],'properties':{'high':{'type':['integer','null']},'max':{'type':['integer','null']},'oom':{'type':['integer','null']},'oom_kill':{'type':['integer','null']}},'required':['high','max','oom','oom_kill']}";

    private const string WatchedSchema =
        "{'type':'array','description':'One entry per cgroup in SYSMON_WATCH_CGROUPS (empty if none). The working set is memory.current minus inactive_file; the percentages and the status rules use it, not memory.current','items':{'type':'object','properties':{'cgroup':{'type':'string','description':'Cgroup path below the cgroup2 root'},'name':{'type':'string','description':'Last path segment'},'present':{'type':'boolean','description':'false while the cgroup does not exist (it may appear later, for example at login); every value below is then null'},'memory_current_mib':" + WatchedNum
        + ",'working_set_mib':" + WatchedNum + ",'memory_anon_mib':" + WatchedNum + ",'memory_file_mib':" + WatchedNum
        + ",'memory_high_mib':{'type':['number','null'],'description':'memory.high in MiB; null = max'},'memory_max_mib':{'type':['number','null'],'description':'memory.max in MiB; null = max'},'swap_current_mib':" + WatchedNum + ",'swap_max_mib':" + WatchedNum
        + ",'limit':{'type':['string','null'],'enum':['high','max',null],'description':'The limit pct_of_limit refers to: memory.high if set, else memory.max; null if both are max'},'pct_of_limit':{'type':['number','null'],'description':'Working set in percent of that limit'},'events':" + WatchedEventsSchema
        + ",'psi_memory':" + WatchedPsi + ",'stall_rate_pct':{'type':['number','null'],'description':'Stall rate of the cgroup memory PSI full line in percent of wall time since the monitor previous sample (growth of its total counter); null when unknown (first sample, a tool call right after a sample, no counter). Used only to clear a stalled-cgroup critical that avg10 still shows, never to raise one'}},'required':['cgroup','name','present','memory_current_mib','working_set_mib','memory_anon_mib','memory_file_mib','memory_high_mib','memory_max_mib','swap_current_mib','swap_max_mib','limit','pct_of_limit','events','psi_memory','stall_rate_pct']}}";

    public static readonly string HealthOutput = Q(
        "{'type':'object','properties':{'status':" + Status
        + ",'fresh_status':" + Status
        + ",'monitor_status':{'anyOf':[" + Status + ",{'type':'null'}]},'reasons':{'type':'array','items':{'type':'string'}},'notes':{'type':'array','items':{'type':'string'},'description':'Informational lines that never change the status'},'memory':" + MemoryOrNull
        + ",'psi_memory':" + PsiResourceOrNull
        + ",'psi_memory_some_rate_pct':{'type':['number','null'],'description':'Stall rate of memory PSI some in percent of wall time over the last psi_fast_window_s (growth of total_us), null without enough history, without totals or with psi_fast_window_s=0. Used only to clear a memory PSI condition that avg10 still shows, never to raise one'},'psi_memory_full_rate_pct':{'type':['number','null'],'description':'Same for memory PSI full'}"
        + ",'psi_io':" + PsiResourceOrNull
        + ",'psi_cpu':" + PsiResourceOrNull
        + ",'disk_busy_pct':{'type':['number','null'],'description':'Utilisation 0..100 of the busiest bottom-layer block device (io_ticks), averaged over the last 10 s (or the standalone sample window), null without data'},'disk_queue_depth':{'type':['number','null'],'description':'Average queue depth (weighted I/O time per wall time) of the most loaded bottom-layer block device, averaged over the last 10 s (or the standalone sample window), null without data'},'disk_window_s':{'type':['number','null'],'description':'Length in seconds of the window behind disk_busy_pct and disk_queue_depth'},'io_psi_without_disk_activity':{'type':'boolean','description':'IO PSI is above io_full_warn but no disk is congested (queue depth below io_queue_min and utilisation below io_busy_min), so it is not counted; the name is kept for compatibility'},'last_kill_at':{'type':['string','null'],'description':'Journal timestamp of the newest earlyoom or kernel OOM kill the journal followers know; null when no follower is running or none saw a kill'}"
        + ",'watched':" + WatchedSchema
        + ",'disks':{'type':'array','items':{'type':'object','properties':{'mount':{'type':'string'},'avail_pct':{'type':['number','null']},'avail_mib':{'type':['integer','null']},'inodes_free_pct':{'type':['number','null']},'docker_data':{'type':'boolean'}},'required':['mount','avail_pct','avail_mib','inodes_free_pct','docker_data']}}"
        + ",'server_rss_mib':{'type':['number','null'],'description':'Resident memory (VmRSS) of this server process in MiB, from /proc/self/status; null if unreadable'},'server_rss_peak_mib':{'type':['number','null'],'description':'Peak resident memory (VmHWM) of this server process in MiB since it started; null if unreadable'},'sampled_at':{'type':'string','format':'date-time'}},'required':['status','fresh_status','monitor_status','reasons','notes','memory','psi_memory','psi_memory_some_rate_pct','psi_memory_full_rate_pct','psi_io','psi_cpu','disk_busy_pct','disk_queue_depth','disk_window_s','io_psi_without_disk_activity','last_kill_at','watched','disks','server_rss_mib','server_rss_peak_mib','sampled_at']}");

    public static readonly string MemoryOutput = Q(Memory);

    public static readonly string PressureOutput = Q(
        "{'type':'object','properties':{'cpu':" + PsiResourceOrNull + ",'memory':" + PsiResourceOrNull
        + ",'io':" + PsiResourceOrNull + "},'required':['cpu','memory','io']}");

    public static readonly string ZramOutput = Q(
        "{'type':'object','properties':{'devices':{'type':'array','items':{'type':'object','properties':{'name':{'type':'string'},'disksize_mib':{'type':'integer'},'stored_data_mib':{'type':'integer'},'compressed_mib':{'type':'integer'},'ram_used_mib':{'type':'integer'},'ratio':{'type':['number','null']}},'required':['name','disksize_mib','stored_data_mib','compressed_mib','ram_used_mib','ratio']}}},'required':['devices']}");

    public static readonly string LoadOutput = Q(
        "{'type':'object','properties':{'load1':{'type':'number'},'load5':{'type':'number'},'load15':{'type':'number'},'cpus':{'type':'integer'}},'required':['load1','load5','load15','cpus']}");

    public static readonly string TopOutput = Q(
        "{'type':'object','properties':{'processes':{'type':'array','items':{'type':'object','properties':{'pid':{'type':'integer'},'name':{'type':'string'},'rss_mib':{'type':'integer'},'cgroup':{'type':['string','null']},'container_id':{'type':['string','null'],'description':'12-char container id, or build:<buildid> for a BuildKit RUN step; matches the containers tool id'}},'required':['pid','name','rss_mib','cgroup','container_id']}}},'required':['processes']}");

    public static readonly string EarlyOomOutput = Q(
        "{'type':'object','properties':{'active':{'type':'string'},'kernel_oom_kill_total':{'type':['integer','null']},'journal':{'type':'string','enum':['following','read','unreadable','absent']},'kernel_journal':{'type':'string','enum':['following','read','unreadable','absent'],'description':'Where the kernel OOM kills came from (journalctl -k); absent when the machine has no journal'},'recent_log':{'type':'string'},'kills_in_log':{'type':'integer'},'kills':{'type':'array','items':{'type':'object','properties':{'at':{'type':['string','null']},'killer':{'type':'string','enum':['earlyoom','kernel'],'description':'Who killed it: earlyoom, or the kernel OOM killer'},'signal':{'type':'string','enum':['SIGTERM','SIGKILL']},'pid':{'type':'integer'},'name':{'type':'string'},'rss_mib':{'type':['integer','null']},'uid':{'type':['integer','null']},'user':{'type':['string','null']},'ppid':{'type':['integer','null']},'parent':{'type':['string','null'],'description':'Name of the parent process'},'cgroup':{'type':['string','null']},'unit':{'type':['string','null'],'description':'systemd unit of the cgroup, e.g. docker-<id>.scope or session-3.scope'},'container_id':{'type':['string','null'],'description':'12-char container id; matches the containers tool id'},'identified_by':{'type':['string','null'],'enum':['live','snapshot','kernel',null],'description':'How the victim was identified; kernel = taken from the kernel log lines; null when it was gone and not in the snapshot'},'constraint':{'type':['string','null'],'enum':['memcg','global',null],'description':'Kernel kills: memcg = the victim cgroup hit its own memory limit, global = the machine ran out of memory; null for earlyoom kills or when unknown'},'memcg':{'type':['string','null'],'description':'Kernel memcg kills: the cgroup that hit its limit (oom_memcg)'},'memory_max_mib':{'type':['integer','null'],'description':'Kernel memcg kills: the memory limit of that cgroup, null if unknown'},'oom_score_adj':{'type':['integer','null'],'description':'Kernel kills: the victim oom_score_adj'}},'required':['at','killer','signal','pid','name','rss_mib','uid','user','ppid','parent','cgroup','unit','container_id','identified_by','constraint','memcg','memory_max_mib','oom_score_adj']}}},'required':['active','kernel_oom_kill_total','journal','kernel_journal','recent_log','kills_in_log','kills']}");

    public static readonly string PeaksOutput = Q(
        "{'type':'object','properties':{'window_s':{'type':'integer'},'sample_count':{'type':'integer'},'min_ram_available_pct':{'type':['number','null']},'min_ram_available_mib':{'type':['integer','null']},'min_swap_free_pct':{'type':['number','null']},'max_ram_drop_pp':{'type':['number','null']},'max_server_rss_mib':{'type':['number','null'],'description':'Largest resident memory (VmRSS) of this server process over the window, in MiB; null without data'},'max_psi_some_avg10':{'type':['number','null']},'max_psi_full_avg10':{'type':['number','null']},'max_psi_io_full_avg10':{'type':['number','null']},'max_psi_cpu_some_avg10':{'type':['number','null']},'min_disk_avail_pct':{'type':['number','null']},'min_disk_mount':{'type':['string','null']},'min_docker_data_avail_pct':{'type':['number','null']},'worst_status':" + Status
        + ",'kernel_oom_kills':{'type':['integer','null']},'containers':{'type':'array','description':'The top containers by memory_peak_mib, plus every container with oom_kills > 0 (at most as many extra rows as the top count), sorted by memory_peak_mib','items':{'type':'object','properties':{'id':{'type':'string'},'kind':{'type':'string','enum':['container','daemon','build']},'runtime':{'type':'string'},'cpu_pct_max':{'type':['number','null']},'io_mib_s_max':{'type':['number','null']},'memory_peak_mib':{'type':'number','description':'Largest memory of the container: its own memory.peak when the kernel has it (a peak that grew since the previous observation counts in the window), else the largest sampled memory.current'},'oom_kills':{'type':'integer','description':'Kernel OOM kills of a process of this container seen in the window'},'last_seen':{'type':'string','format':'date-time'}},'required':['id','kind','runtime','cpu_pct_max','io_mib_s_max','memory_peak_mib','oom_kills','last_seen']}},'watched':{'type':'array','description':'Per watched cgroup (SYSMON_WATCH_CGROUPS) that existed in the window','items':{'type':'object','properties':{'cgroup':{'type':'string'},'name':{'type':'string'},'max_working_set_mib':{'type':'number'},'max_pct_of_limit':{'type':['number','null']},'max_psi_some_avg10':{'type':['number','null']},'oom_kills':{'type':'integer','description':'Growth of memory.events oom_kill in the window'}},'required':['cgroup','name','max_working_set_mib','max_pct_of_limit','max_psi_some_avg10','oom_kills']}},'transitions':{'type':'array','items':{'type':'object','properties':{'at':{'type':'string','format':'date-time'},'from':" + Status
        + ",'to':" + Status
        + ",'reasons':{'type':'array','items':{'type':'string'}}},'required':['at','from','to','reasons']}}},'required':['window_s','sample_count','min_ram_available_pct','min_ram_available_mib','min_swap_free_pct','max_ram_drop_pp','max_server_rss_mib','max_psi_some_avg10','max_psi_full_avg10','max_psi_io_full_avg10','max_psi_cpu_some_avg10','min_disk_avail_pct','min_disk_mount','min_docker_data_avail_pct','worst_status','kernel_oom_kills','containers','watched','transitions']}");

    public static readonly string DiskOutput = Q(
        "{'type':'object','properties':{'mounts':{'type':'array','items':{'type':'object','properties':{'mount':{'type':'string'},'fs_type':{'type':'string'},'visible':{'type':'boolean'},'size_mib':{'type':['integer','null']},'avail_mib':{'type':['integer','null']},'avail_pct':{'type':['number','null']},'inodes_total':{'type':['integer','null']},'inodes_free_pct':{'type':['number','null']},'bind_mounts':{'type':'integer'},'docker_data':{'type':'boolean'},'excluded':{'type':'boolean'},'error':{'type':['string','null']}},'required':['mount','fs_type','visible','size_mib','avail_mib','avail_pct','inodes_total','inodes_free_pct','bind_mounts','docker_data','excluded','error']}}},'required':['mounts']}");

    public static readonly string ContainersInput = Q(
        "{'type':'object','properties':{'limit':{'type':'integer','description':'How many rows to return (clamped to 1..50).','default':20,'minimum':1,'maximum':50},'sort':{'type':'string','description':'Order of the rows: memory (current), cpu (cpu_pct) or io (read + write MiB/s).','enum':['memory','cpu','io'],'default':'memory'}},'additionalProperties':false}");

    private const string Pressure =
        "{'type':['object','null'],'properties':{'some_avg10':{'type':['number','null']},'full_avg10':{'type':['number','null']}},'required':['some_avg10','full_avg10']}";

    private const string ContainerNum = "{'type':['number','null']}";

    public static readonly string ContainersOutput = Q(
        "{'type':'object','properties':{'cgroup_version':{'type':['integer','null']},'containers_total':{'type':'integer'},'rate_window_ms':{'type':'integer'},'rate_source':{'type':'string','enum':['monitor','sampled']},'containers':{'type':'array','items':{'type':'object','properties':{'id':{'type':'string'},'kind':{'type':'string','enum':['container','daemon','build']},'runtime':{'type':'string'},'cgroup':{'type':'string'},"
        + "'memory_current_mib':" + ContainerNum + ",'memory_anon_mib':" + ContainerNum + ",'memory_file_mib':" + ContainerNum + ",'memory_peak_mib':" + ContainerNum + ",'memory_max_mib':" + ContainerNum + ",'memory_pct_of_host':" + ContainerNum
        + ",'oom_events':{'type':['integer','null']},'oom_kills':{'type':['integer','null']},'pids':{'type':['integer','null']},'cpu_usage_sec':" + ContainerNum
        + ",'cpu_max_cores':" + ContainerNum + ",'cpu_nr_throttled':{'type':['integer','null']},'cpu_throttled_s':" + ContainerNum
        + ",'io_read_mib':" + ContainerNum + ",'io_write_mib':" + ContainerNum
        + ",'cpu_pct':" + ContainerNum + ",'cpu_throttled_pct':" + ContainerNum + ",'io_read_mib_s':" + ContainerNum + ",'io_write_mib_s':" + ContainerNum
        + ",'psi':{'type':'object','properties':{'cpu':" + Pressure + ",'memory':" + Pressure + ",'io':" + Pressure + "},'required':['cpu','memory','io']},'main_process':{'type':['string','null']}},"
        + "'required':['id','kind','runtime','cgroup','memory_current_mib','memory_anon_mib','memory_file_mib','memory_peak_mib','memory_max_mib','memory_pct_of_host','oom_events','oom_kills','pids','cpu_usage_sec','cpu_max_cores','cpu_nr_throttled','cpu_throttled_s','io_read_mib','io_write_mib','cpu_pct','cpu_throttled_pct','io_read_mib_s','io_write_mib_s','psi','main_process']}},'note':{'type':['string','null']}},'required':['cgroup_version','containers_total','rate_window_ms','rate_source','containers','note']}");

    public static readonly string EventsInput = Q(
        "{'type':'object','properties':{'window_s':{'type':'integer','description':'Look-back window in seconds (clamped to 1..retention_s, 172800).','default':86400,'minimum':1,'maximum':172800},'kind':{'type':'string','description':'Which events: status (health status changes), kill (OOM kills), service (service start and stop) or all.','enum':['status','kill','service','all'],'default':'all'},'limit':{'type':'integer','description':'How many events to return, newest first (clamped to 1..500).','default':50,'minimum':1,'maximum':500}},'additionalProperties':false}");

    private const string NullableString = "{'type':['string','null']}";

    private const string EventKillSchema =
        "{'type':['object','null'],'properties':{'at':" + NullableString + ",'killer':{'type':'string','enum':['earlyoom','kernel']},'signal':{'type':'string','enum':['SIGTERM','SIGKILL']},'pid':{'type':'integer'},'name':{'type':'string'},'rss_mib':{'type':['integer','null']},'uid':{'type':['integer','null']},'user':" + NullableString
        + ",'ppid':{'type':['integer','null']},'parent':" + NullableString + ",'cgroup':" + NullableString + ",'unit':" + NullableString + ",'container_id':" + NullableString + ",'identified_by':{'type':['string','null'],'enum':['live','snapshot','kernel',null]},'constraint':{'type':['string','null'],'enum':['memcg','global',null]},'memcg':" + NullableString + ",'memory_max_mib':{'type':['integer','null']},'oom_score_adj':{'type':['integer','null']}},'required':['at','killer','signal','pid','name','rss_mib','uid','user','ppid','parent','cgroup','unit','container_id','identified_by','constraint','memcg','memory_max_mib','oom_score_adj']}";

    private const string EventServiceSchema =
        "{'type':['object','null'],'description':'Set for kind service: the service started or stopped; to is the effective health status then','properties':{'action':{'type':'string','enum':['start','stop']},'version':" + NullableString + "},'required':['action','version']}";

    private const string EventSnapshotSchema =
        "{'type':'object','properties':{'ram_available_pct':" + ContainerNum + ",'swap_free_pct':" + ContainerNum + ",'psi_memory_some_avg10':" + ContainerNum + ",'psi_memory_full_avg10':" + ContainerNum
        + ",'psi_io_full_avg10':" + ContainerNum + ",'psi_cpu_some_avg10':" + ContainerNum
        + ",'top_processes':{'type':'array','items':{'type':'object','properties':{'pid':{'type':'integer'},'name':{'type':'string'},'uid':{'type':['integer','null']},'rss_mib':{'type':'integer'},'container_id':" + NullableString + ",'unit':" + NullableString + "},'required':['pid','name','uid','rss_mib','container_id','unit']}}"
        + ",'top_containers':{'type':'array','items':{'type':'object','properties':{'id':{'type':'string'},'kind':{'type':'string'},'memory_current_mib':" + ContainerNum + ",'memory_anon_mib':" + ContainerNum + ",'memory_file_mib':" + ContainerNum + ",'cpu_pct':" + ContainerNum + ",'cpu_throttled_pct':" + ContainerNum + ",'io_read_mib_s':" + ContainerNum + ",'io_write_mib_s':" + ContainerNum
        + "},'required':['id','kind','memory_current_mib','memory_anon_mib','memory_file_mib','cpu_pct','cpu_throttled_pct','io_read_mib_s','io_write_mib_s']}}"
        + ",'watched':{'type':'array','description':'Watched cgroups (SYSMON_WATCH_CGROUPS) that existed at the time','items':{'type':'object','properties':{'name':{'type':'string'},'working_set_mib':" + ContainerNum + ",'pct_of_limit':" + ContainerNum + "},'required':['name','working_set_mib','pct_of_limit']}}},'required':['ram_available_pct','swap_free_pct','psi_memory_some_avg10','psi_memory_full_avg10','psi_io_full_avg10','psi_cpu_some_avg10','top_processes','top_containers','watched']}";

    public static readonly string EventsOutput = Q(
        "{'type':'object','properties':{'persistent':{'type':'boolean','description':'Events are written to the state directory and survive a restart; false means memory only'},'retention_s':{'type':'integer'},'events':{'type':'array','items':{'type':'object','properties':{'at':{'type':'string','format':'date-time'},'kind':{'type':'string','enum':['status','kill','service']},'from':{'anyOf':[" + Status + ",{'type':'null'}]},'to':{'anyOf':[" + Status
        + ",{'type':'null'}]},'reasons':{'type':['array','null'],'items':{'type':'string'}},'kill':" + EventKillSchema + ",'service':" + EventServiceSchema + ",'snapshot':" + EventSnapshotSchema
        + ",'dropped':{'type':'integer','description':'Events the rate limit (60 per minute) discarded just before this one'}},'required':['at','kind','from','to','reasons','kill','service','snapshot','dropped']}},'dropped_total':{'type':'integer'}},'required':['persistent','retention_s','events','dropped_total']}");
}
