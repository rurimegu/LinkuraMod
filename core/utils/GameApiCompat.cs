using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Godot;
using MegaCrit.Sts2.Core.Bindings.MegaSpine;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Commands.Builders;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Hooks;
using MegaCrit.Sts2.Core.Localization.DynamicVars;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.ValueProps;

namespace RuriMegu.Core.Utils;

/// <summary>
/// Bridges game API calls whose signatures differ across STS2 versions (0.107.1, 0.111.0, 0.113.0, 0.114.0+).
/// </summary>
public static class GameApiCompat {
  private const int MAX_SPINE_READY_WAIT_FRAMES = 600;

  private static readonly MethodInfo _setSpineAnimation = typeof(MegaAnimationState).GetMethod(
    nameof(MegaAnimationState.SetAnimation), [typeof(string), typeof(bool), typeof(int)])
    ?? throw new MissingMethodException(typeof(MegaAnimationState).FullName, nameof(MegaAnimationState.SetAnimation));
  private static readonly MethodInfo _addSpineAnimation = typeof(MegaAnimationState).GetMethod(
    nameof(MegaAnimationState.AddAnimation), [typeof(string), typeof(float), typeof(bool), typeof(int)])
    ?? throw new MissingMethodException(typeof(MegaAnimationState).FullName, nameof(MegaAnimationState.AddAnimation));
  private static readonly MethodInfo _tryGetAnimationState = typeof(MegaSprite).GetMethod(
    "TryGetAnimationState", Type.EmptyTypes);

  private static readonly Func<AttackCommand, CardModel, CardPlay, AttackCommand> _fromCardWithPlay;
  private static readonly Func<AttackCommand, CardModel, AttackCommand> _fromCardWithoutPlay;
  private static readonly Func<PlayerChoiceContext, Creature, DamageVar, Creature, CardModel, CardPlay, Task<IEnumerable<DamageResult>>> _damageCardWithPlay;
  private static readonly Func<PlayerChoiceContext, Creature, DamageVar, Creature, CardModel, Task<IEnumerable<DamageResult>>> _damageCardWithoutPlay;
  private static readonly Func<PlayerChoiceContext, IEnumerable<Creature>, decimal, ValueProp, Creature, CardModel, CardPlay, ModifyDamageHookType, Task<IEnumerable<DamageResult>>> _damageTargetsWithHookType;
  private static readonly Func<PlayerChoiceContext, IEnumerable<Creature>, decimal, ValueProp, Creature, CardModel, CardPlay, Task<IEnumerable<DamageResult>>> _damageTargetsWithPlay;
  private static readonly Func<PlayerChoiceContext, IEnumerable<Creature>, decimal, ValueProp, Creature, CardModel, Task<IEnumerable<DamageResult>>> _damageTargetsWithoutPlay;
  private static readonly MethodInfo _damageTargetsFallback;
  private static readonly object[] _damageTargetsFallbackDefaults;
  private static readonly ConstructorInfo _cardRewardCtor;
  private static readonly object[] _cardRewardTrailingDefaults;

  static GameApiCompat() {
    Type commandType = typeof(AttackCommand);
    MethodInfo withPlay = commandType.GetMethod(nameof(AttackCommand.FromCard), [typeof(CardModel), typeof(CardPlay)]);
    if (withPlay != null) {
      _fromCardWithPlay = withPlay.CreateDelegate<Func<AttackCommand, CardModel, CardPlay, AttackCommand>>();
    } else if (commandType.GetMethod(nameof(AttackCommand.FromCard), [typeof(CardModel)]) is MethodInfo withoutPlay) {
      _fromCardWithoutPlay = withoutPlay.CreateDelegate<Func<AttackCommand, CardModel, AttackCommand>>();
    } else {
      throw new MissingMethodException(commandType.FullName, nameof(AttackCommand.FromCard));
    }

    Type creatureCmdType = typeof(CreatureCmd);
    MethodInfo cardWithPlay = creatureCmdType.GetMethod(nameof(CreatureCmd.Damage),
      [typeof(PlayerChoiceContext), typeof(Creature), typeof(DamageVar), typeof(Creature), typeof(CardModel), typeof(CardPlay)]);
    if (cardWithPlay != null) {
      _damageCardWithPlay = cardWithPlay.CreateDelegate<Func<PlayerChoiceContext, Creature, DamageVar, Creature, CardModel, CardPlay, Task<IEnumerable<DamageResult>>>>();
    } else if (creatureCmdType.GetMethod(nameof(CreatureCmd.Damage),
      [typeof(PlayerChoiceContext), typeof(Creature), typeof(DamageVar), typeof(Creature), typeof(CardModel)]) is MethodInfo cardWithoutPlay) {
      _damageCardWithoutPlay = cardWithoutPlay.CreateDelegate<Func<PlayerChoiceContext, Creature, DamageVar, Creature, CardModel, Task<IEnumerable<DamageResult>>>>();
    } else {
      throw new MissingMethodException(creatureCmdType.FullName, nameof(CreatureCmd.Damage));
    }

    MethodInfo targetsWithHookType = creatureCmdType.GetMethod(nameof(CreatureCmd.Damage),
      [typeof(PlayerChoiceContext), typeof(IEnumerable<Creature>), typeof(decimal), typeof(ValueProp), typeof(Creature), typeof(CardModel), typeof(CardPlay), typeof(ModifyDamageHookType)]);
    if (targetsWithHookType != null) {
      _damageTargetsWithHookType = targetsWithHookType.CreateDelegate<Func<PlayerChoiceContext, IEnumerable<Creature>, decimal, ValueProp, Creature, CardModel, CardPlay, ModifyDamageHookType, Task<IEnumerable<DamageResult>>>>();
    } else if (creatureCmdType.GetMethod(nameof(CreatureCmd.Damage),
      [typeof(PlayerChoiceContext), typeof(IEnumerable<Creature>), typeof(decimal), typeof(ValueProp), typeof(Creature), typeof(CardModel), typeof(CardPlay)]) is MethodInfo targetsWithPlay) {
      _damageTargetsWithPlay = targetsWithPlay.CreateDelegate<Func<PlayerChoiceContext, IEnumerable<Creature>, decimal, ValueProp, Creature, CardModel, CardPlay, Task<IEnumerable<DamageResult>>>>();
    } else if (creatureCmdType.GetMethod(nameof(CreatureCmd.Damage),
      [typeof(PlayerChoiceContext), typeof(IEnumerable<Creature>), typeof(decimal), typeof(ValueProp), typeof(Creature), typeof(CardModel)]) is MethodInfo targetsWithoutPlay) {
      _damageTargetsWithoutPlay = targetsWithoutPlay.CreateDelegate<Func<PlayerChoiceContext, IEnumerable<Creature>, decimal, ValueProp, Creature, CardModel, Task<IEnumerable<DamageResult>>>>();
    } else {
      Type[] requiredPrefix = [typeof(PlayerChoiceContext), typeof(IEnumerable<Creature>), typeof(decimal), typeof(ValueProp), typeof(Creature), typeof(CardModel), typeof(CardPlay)];
      MethodInfo fallback = FindMethodWithOptionalTail(creatureCmdType, nameof(CreatureCmd.Damage), requiredPrefix);
      if (fallback == null) {
        throw new MissingMethodException(creatureCmdType.FullName, nameof(CreatureCmd.Damage));
      }
      _damageTargetsFallback = fallback;
      _damageTargetsFallbackDefaults = GetTrailingDefaults(fallback.GetParameters(), requiredPrefix.Length);
    }

    Type[] cardRewardPrefix = [typeof(CardCreationOptions), typeof(int), typeof(Player)];
    _cardRewardCtor = FindConstructorWithOptionalTail(typeof(CardReward), cardRewardPrefix)
      ?? throw new MissingMethodException(typeof(CardReward).FullName, ".ctor");
    _cardRewardTrailingDefaults = GetTrailingDefaults(_cardRewardCtor.GetParameters(), cardRewardPrefix.Length);
  }

  private static MethodInfo FindMethodWithOptionalTail(Type type, string name, Type[] prefix) {
    return type.GetMethods(BindingFlags.Public | BindingFlags.Static)
      .Where(m => m.Name == name)
      .Where(m => MatchesPrefixWithOptionalTail(m.GetParameters(), prefix))
      .OrderBy(m => m.GetParameters().Length)
      .FirstOrDefault();
  }

  private static ConstructorInfo FindConstructorWithOptionalTail(Type type, Type[] prefix) {
    return type.GetConstructors(BindingFlags.Public | BindingFlags.Instance)
      .Where(c => MatchesPrefixWithOptionalTail(c.GetParameters(), prefix))
      .OrderBy(c => c.GetParameters().Length)
      .FirstOrDefault();
  }

  private static bool MatchesPrefixWithOptionalTail(ParameterInfo[] parameters, Type[] prefix) {
    if (parameters.Length < prefix.Length) return false;
    for (int i = 0; i < prefix.Length; i++) {
      if (parameters[i].ParameterType != prefix[i]) return false;
    }
    for (int i = prefix.Length; i < parameters.Length; i++) {
      if (!parameters[i].HasDefaultValue) return false;
    }
    return true;
  }

  private static object[] GetTrailingDefaults(ParameterInfo[] parameters, int prefixLength) {
    int count = parameters.Length - prefixLength;
    if (count <= 0) return [];
    object[] defaults = new object[count];
    for (int i = 0; i < count; i++) {
      defaults[i] = parameters[prefixLength + i].DefaultValue;
    }
    return defaults;
  }

  public static AttackCommand FromCardCompat(this AttackCommand command, CardModel card, CardPlay play) {
    if (_fromCardWithPlay != null) return _fromCardWithPlay(command, card, play);
    return _fromCardWithoutPlay(command, card);
  }

  public static Task<IEnumerable<DamageResult>> DamageCard(PlayerChoiceContext context, Creature target,
      DamageVar damage, Creature dealer, CardModel card, CardPlay play) {
    if (_damageCardWithPlay != null) return _damageCardWithPlay(context, target, damage, dealer, card, play);
    return _damageCardWithoutPlay(context, target, damage, dealer, card);
  }

  public static Task<IEnumerable<DamageResult>> DamageTargets(PlayerChoiceContext context, IEnumerable<Creature> targets,
      decimal amount, ValueProp props, Creature dealer, CardModel card, CardPlay play = null) {
    if (_damageTargetsWithHookType != null)
      return _damageTargetsWithHookType(context, targets, amount, props, dealer, card, play, ModifyDamageHookType.All);
    if (_damageTargetsWithPlay != null)
      return _damageTargetsWithPlay(context, targets, amount, props, dealer, card, play);
    if (_damageTargetsWithoutPlay != null)
      return _damageTargetsWithoutPlay(context, targets, amount, props, dealer, card);

    object[] args = new object[7 + _damageTargetsFallbackDefaults.Length];
    args[0] = context;
    args[1] = targets;
    args[2] = amount;
    args[3] = props;
    args[4] = dealer;
    args[5] = card;
    args[6] = play;
    Array.Copy(_damageTargetsFallbackDefaults, 0, args, 7, _damageTargetsFallbackDefaults.Length);
    return (Task<IEnumerable<DamageResult>>)_damageTargetsFallback.Invoke(null, args);
  }

  public static CardReward CreateCardReward(CardCreationOptions options, int cardCount, Player player) {
    object[] args = new object[3 + _cardRewardTrailingDefaults.Length];
    args[0] = options;
    args[1] = cardCount;
    args[2] = player;
    Array.Copy(_cardRewardTrailingDefaults, 0, args, 3, _cardRewardTrailingDefaults.Length);
    return (CardReward)_cardRewardCtor.Invoke(args);
  }

  public static CardPlay CreateAutoPlay(CardModel card, PileType resultPile, Player player) {
    CardPlay play = Activator.CreateInstance<CardPlay>();
    Set(nameof(CardPlay.Card), card);
    Set(nameof(CardPlay.Target), null);
    Set(nameof(CardPlay.ResultPile), resultPile);
    Set(nameof(CardPlay.Resources), new ResourceInfo { EnergySpent = 0, EnergyValue = 0, StarsSpent = 0, StarValue = 0 });
    Set(nameof(CardPlay.IsAutoPlay), true);
    Set(nameof(CardPlay.PlayIndex), 0);
    Set(nameof(CardPlay.PlayCount), 1);
    if (typeof(CardPlay).GetProperty("Player") is PropertyInfo playerProperty)
      playerProperty.SetValue(play, player);
    return play;

    void Set(string name, object value) {
      PropertyInfo property = typeof(CardPlay).GetProperty(name)
        ?? throw new MissingMemberException(typeof(CardPlay).FullName, name);
      property.SetValue(play, value);
    }
  }

  public static MegaAnimationState TryGetAnimationState(MegaSprite sprite) {
    if (sprite == null || !GodotObject.IsInstanceValid(sprite.BoundObject)) return null;
    if (_tryGetAnimationState != null) {
      return (MegaAnimationState)_tryGetAnimationState.Invoke(sprite, null);
    }
    try {
      return sprite.GetAnimationState();
    } catch (InvalidOperationException) {
      return null;
    }
  }

  public static void RunWhenSpineReady(Node host, MegaSprite sprite, Action<MegaAnimationState> onReady) {
    if (host == null || sprite == null || onReady == null) return;
    MegaAnimationState state = TryGetAnimationState(sprite);
    if (state != null) {
      onReady(state);
      return;
    }
    _ = WaitForSpineReadyAsync(host, sprite, onReady);
  }

  private static async Task WaitForSpineReadyAsync(Node host, MegaSprite sprite, Action<MegaAnimationState> onReady) {
    int framesWaited = 0;
    while (GodotObject.IsInstanceValid(host) && GodotObject.IsInstanceValid(sprite.BoundObject)) {
      MegaAnimationState state = TryGetAnimationState(sprite);
      if (state != null) {
        onReady(state);
        return;
      }
      if (framesWaited >= MAX_SPINE_READY_WAIT_FRAMES) {
        LinkuraMod.Logger?.Warn($"[GameApiCompat] Timed out waiting for Spine animation state on {host.Name}.");
        return;
      }
      SceneTree tree = host.GetTree();
      if (tree == null) return;
      await host.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
      framesWaited++;
    }
  }

  public static void PlaySpineAnimation(SpineAnimationAccess spine, string animation, string idleAnimation) {
    MegaAnimationState state;
    try {
      state = spine.GetAnimationState();
    } catch (InvalidOperationException) {
      return;
    }
    if (state == null) return;

    SetSpineAnimation(state, animation, false);
    _addSpineAnimation.Invoke(state, [idleAnimation, 0f, true, 0]);
  }

  public static void SetSpineAnimation(MegaAnimationState state, string animation, bool loop) {
    if (state == null) return;
    _setSpineAnimation.Invoke(state, [animation, loop, 0]);
  }
}
