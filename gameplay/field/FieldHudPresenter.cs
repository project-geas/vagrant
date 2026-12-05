// SPDX-License-Identifier: AGPL-3.0-only
using System.Collections.Generic;
using Wol.Engine.Display;
using Wol.Games.Vagrant.Battle;
using Wol.Games.Vagrant.Installation;

namespace Wol.Games.Vagrant.Field;

/// <summary>
/// Owns the field screen's top-left HP, MP and RISK block and the body-condition figure at its bottom-left:
/// the bars, digits and limb pieces the battle HUD draws (BATTLE.PRG's HUD), which retail shows while the party
/// walks the field and hides while an event runs. Both sit on the console's 320-column grid.
/// </summary>
public sealed class FieldHudPresenter
{
    private readonly IScreenOverlay _overlay;
    private readonly OverlayLayer _layer;
    private HudLetteringLayout? _lettering;
    private bool _shown;
    private int _hp, _maxHp, _mp, _maxMp, _risk;
    private readonly int[] _limbs = { 4, 4, 4, 4, 4 };

    public FieldHudPresenter(IScreenOverlay overlay, float visibleLines, float pixelAspect)
    {
        _overlay = overlay;
        _layer = new OverlayLayer { VirtualWidth = 320f, VirtualHeight = visibleLines, PixelAspect = pixelAspect };
    }

    public void Configure(HudLetteringLayout? lettering)
    {
        _lettering = lettering;
    }

    /// <summary>Sets the block's values and whether it shows, and redraws the layer when they change.</summary>
    public void Set(bool shown, int hp, int maxHp, int mp, int maxMp, int risk, IReadOnlyList<BattleLimb>? limbs)
    {
        bool changed = shown != _shown || hp != _hp || maxHp != _maxHp || mp != _mp || maxMp != _maxMp || risk != _risk;
        _shown = shown;
        _hp = hp;
        _maxHp = maxHp;
        _mp = mp;
        _maxMp = maxMp;
        _risk = risk;
        for (int i = 0; i < _limbs.Length; i++)
        {
            int state = limbs != null && i < limbs.Count ? BattleHudState.LimbState(limbs[i].Hp, limbs[i].MaxHp) : 4;
            changed |= state != _limbs[i];
            _limbs[i] = state;
        }
        if (!changed) return;
        _layer.Clear();
        if (_shown)
        {
            BattleHudPresenter.ComposeBlock(_layer, _lettering, 1, _mp, _maxMp);
            BattleHudPresenter.ComposeBlock(_layer, _lettering, 0, _hp, _maxHp);
            BattleHudPresenter.ComposeRisk(_layer, _lettering, _risk);
            BattleHudPresenter.ComposeFigure(_layer, _limbs, drawn: false);
        }
        _overlay.SetLayer("field_hud", _layer);
    }
}
