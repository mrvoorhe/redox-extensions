using System;
using System.Collections.Generic;
using System.Text;
using RedoxExtensions.Core;
using RedoxExtensions.Listeners.Monitors;

namespace RedoxExtensions.Core;

public class MonitorManager : IDisposable
{
    private CharacterState _characterState;
    private CopyCatMaster _copyCatMaster;
    private FellowshipMonitor _fellowshipMonitor;
    private WorldRecorder _worldRecorder;
    private BankingTracker _bankingTracker;
    private RewardTracker _rewardTracker;
    private StuckDetector _stuckDetector;
    private RouteRecorder _routeRecorder;
    private CommandScheduler _scheduler;
    private MetaChainWatcher _metaChainWatcher;
    private SessionRecorder _sessionRecorder;

    public MonitorManager(IREEventsFireCallbacks rtEventsFireCallbacks)
    {
        this._characterState = new CharacterState(rtEventsFireCallbacks);
        this._copyCatMaster = new CopyCatMaster();
        this._fellowshipMonitor = new FellowshipMonitor();
        this._worldRecorder = new WorldRecorder();
        this._bankingTracker = new BankingTracker();
        this._rewardTracker = new RewardTracker();
        this._stuckDetector = new StuckDetector();
        this._routeRecorder = new RouteRecorder();
        this._scheduler = new CommandScheduler();
        this._metaChainWatcher = new MetaChainWatcher();
        this._sessionRecorder = new SessionRecorder();
    }

    public CopyCatMaster CopyCatMaster => this._copyCatMaster;

    public CharacterState CharacterState => this._characterState;

    public FellowshipMonitor Fellowship => this._fellowshipMonitor;

    public WorldRecorder WorldRecorder => this._worldRecorder;

    public BankingTracker Banking => this._bankingTracker;

    public RewardTracker Rewards => this._rewardTracker;

    public StuckDetector StuckDetector => this._stuckDetector;

    public RouteRecorder RouteRecorder => this._routeRecorder;

    public CommandScheduler Scheduler => this._scheduler;

    public MetaChainWatcher MetaChainWatcher => this._metaChainWatcher;

    public SessionRecorder SessionRecorder => this._sessionRecorder;

    #region IDisposable Members

    public void Dispose()
    {
        this._characterState.Dispose();
        this._copyCatMaster.Dispose();
        this._fellowshipMonitor.Dispose();
        this._bankingTracker.Dispose();
        this._rewardTracker.Dispose();
        this._stuckDetector.Dispose();
        this._routeRecorder.Dispose();
        this._scheduler.Dispose();
        this._metaChainWatcher.Dispose();
        this._sessionRecorder.Dispose();
        this._worldRecorder.Dispose();
    }

    #endregion
}
