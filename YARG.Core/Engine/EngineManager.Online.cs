using System;
using System.Collections.Generic;

namespace YARG.Core.Engine
{
    public readonly struct OnlineSeatStarThresholds
    {
        public readonly int[] Thresholds;
        public readonly EngineManager.EngineContainer.ChartStarPowerPresence StarPowerPresence;

        public OnlineSeatStarThresholds(int[] thresholds,
            EngineManager.EngineContainer.ChartStarPowerPresence starPowerPresence)
        {
            Thresholds = thresholds;
            StarPowerPresence = starPowerPresence;
        }
    }

    public partial class EngineManager
    {
        private const double ONLINE_BAND_BONUS_RETENTION_SECONDS = 0.5;

        private int _remoteStarPowerCount;
        private int _externalBandMemberCount;
        private bool _useOnlineAuthoritativeHappiness;
        private float _onlineAuthoritativeHappiness = 1.0f;

        public int ExternalBandMemberCount => _externalBandMemberCount;
        public int TotalBandMemberCount => _allEngines.Count + _externalBandMemberCount;
        public int LocalStarPowerCount => Math.Max(0, _starpowerCount - _remoteStarPowerCount);

        public void ConfigureOnlineBand(int externalBandMemberCount, bool useOnlineAuthoritativeHappiness)
        {
            _externalBandMemberCount = Math.Max(0, externalBandMemberCount);
            _useOnlineAuthoritativeHappiness = useOnlineAuthoritativeHappiness;
            _remoteStarPowerCount = 0;
            _onlineAuthoritativeHappiness = 1.0f;
            RecalculateBandState();
        }

        public void UpdateExternalBandMemberCount(int externalBandMemberCount)
        {
            _externalBandMemberCount = Math.Max(0, externalBandMemberCount);
        }

        public void SetRemoteStarPowerCount(int remoteActiveStarPowerCount, double inputTime)
        {
            int clamped = Math.Max(0, remoteActiveStarPowerCount);
            int delta = clamped - _remoteStarPowerCount;
            if (delta == 0)
            {
                return;
            }

            _remoteStarPowerCount = clamped;
            int totalLocal = 0;
            for (int i = 0; i < _allEngines.Count; i++)
            {
                if (_allEngines[i].BaseEngine.BaseStats.IsStarPowerActive)
                {
                    totalLocal++;
                }
            }

            _starpowerCount = Math.Max(0, totalLocal + _remoteStarPowerCount);
            UpdateBandMultiplier();

            if (TotalBandMemberCount >= 2)
            {
                DiscardSettledBandBonuses();
                _bandBonusTimeline.ChangePowerCount(inputTime, null!, delta);
            }

            if (_playerFailed && _starpowerCount > 0)
            {
                RevivePlayer();
            }
        }

        public void SetOnlineAuthoritativeHappiness(float bandHappiness, bool anyRemoteFailed)
        {
            _onlineAuthoritativeHappiness = Math.Clamp(bandHappiness, 0f, 1f);
            if (!_noFail && anyRemoteFailed)
            {
                _playerFailed = true;
            }

            if (Happiness >= HAPPINESS_CROWD_THRESHOLD && _previousHappiness < HAPPINESS_CROWD_THRESHOLD)
            {
                OnHappinessOverThreshold?.Invoke();
            }
            else if (Happiness < HAPPINESS_CROWD_THRESHOLD && _previousHappiness >= HAPPINESS_CROWD_THRESHOLD)
            {
                OnHappinessUnderThreshold?.Invoke();
            }

            _previousHappiness = Happiness;
        }

        public void TriggerAuthoritativeOnlineSongFail()
        {
            if (_noFail)
            {
                return;
            }

            _onlineAuthoritativeHappiness = 0f;
            OnSongFailed?.Invoke();
        }

        public void AwardExternalUnisonBonus(double inputTime)
        {
            for (int i = 0; i < _allEngines.Count; i++)
            {
                var engine = _allEngines[i];
                if (engine.Instrument is Instrument.Vocals or Instrument.Harmony or Instrument.PartyVocals)
                {
                    continue;
                }

                engine.SendCommand(EngineCommandType.AwardUnisonBonus);
            }

            OnUnisonPhraseSuccess?.Invoke();
        }

        public static int[] ComputeBandStarScoreCutoffs(IReadOnlyList<OnlineSeatStarThresholds> seats)
        {
            int[] bandStarScoreCutoffs = new int[NUMBER_OF_STAR_SCORE_THRESHOLDS];
            if (seats == null || seats.Count == 0)
            {
                return bandStarScoreCutoffs;
            }

            for (int i = 0; i < NUMBER_OF_STAR_SCORE_THRESHOLDS; i++)
            {
                int totalStarCutoff = 0;
                double bandSpMultiplier = 0.0;
                int validCount = 0;
                for (int s = 0; s < seats.Count; s++)
                {
                    var thresholds = seats[s].Thresholds;
                    if (thresholds == null || thresholds.Length < NUMBER_OF_STAR_SCORE_THRESHOLDS)
                    {
                        continue;
                    }

                    validCount++;
                    totalStarCutoff += thresholds[i];
                    bandSpMultiplier += seats[s].StarPowerPresence switch
                    {
                        EngineContainer.ChartStarPowerPresence.HasUnisons   => 0.265,
                        EngineContainer.ChartStarPowerPresence.HasStarPower => 0.265 / 2.0,
                        EngineContainer.ChartStarPowerPresence.None         => 0.0,
                        _                                                   => 0.0,
                    };
                }

                double totalMultiplier = validCount > 1
                    ? 1.0 + bandSpMultiplier * (validCount - 1.0) / validCount
                    : 1.0;
                bandStarScoreCutoffs[i] = (int) Math.Floor(totalStarCutoff * totalMultiplier);
            }

            return bandStarScoreCutoffs;
        }
    }
}
