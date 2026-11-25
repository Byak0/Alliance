using Alliance.Common.Extensions.AnimationPlayer.Models;
using Alliance.Common.Extensions.PlayerSpawn.Widgets.CharacterPreview;
using JetBrains.Annotations;
using System;
using System.Collections.Generic;
using TaleWorlds.Core.ViewModelCollection.Selector;
using TaleWorlds.Library;
using TaleWorlds.MountAndBlade;

namespace Alliance.Client.Extensions.AnimationPlayer.ViewModels
{
    /// <summary>
    /// ViewModel handling user's bindings of its animation sequences.
    /// </summary>
    internal class ShortcutBinderVM : ViewModel
    {
        private AnimationSet _animSet;

        private AnimationVM _animationVM;
        private SelectorVM<AnimSeqSelectorItemVM> _animSeqSelector;
        private string _shortcut;
        private int _shortcutIndex;

        /// <summary>
        /// List of custom animations that can be binded.
        /// </summary>
        [DataSourceProperty]
        public SelectorVM<AnimSeqSelectorItemVM> AnimationSequenceSelector
        {
            get
            {
                return _animSeqSelector;
            }
            set
            {
                if (value != _animSeqSelector)
                {
                    _animSeqSelector = value;
                    OnPropertyChangedWithValue(value, "CustomAnimationsList");
                }
            }
        }

        /// <summary>
        /// Shortcut name.
        /// </summary>
        [DataSourceProperty]
        public string Shortcut
        {
            get
            {
                return _shortcut;
            }
            set
            {
                if (value != _shortcut)
                {
                    _shortcut = value;
                    OnPropertyChangedWithValue(value, "Shortcut");
                }
            }
        }

        /// <summary>
        /// Shortcut index (from 0 to 8).
        /// </summary>
        [DataSourceProperty]
        public int ShortcutIndex
        {
            get
            {
                return _shortcutIndex;
            }
            set
            {
                if (value != _shortcutIndex)
                {
                    _shortcutIndex = value;
                    OnPropertyChangedWithValue(value, "ShortcutIndex");
                }
            }
        }

        public ShortcutBinderVM(AnimationVM animationVM, AnimationSet animSet, int shortcutIndex, string shortcut)
        {
            _animationVM = animationVM;
            _animSet = animSet;
            ShortcutIndex = shortcutIndex;
            Shortcut = shortcut;

            AnimationSequenceSelector = new SelectorVM<AnimSeqSelectorItemVM>(0, null);

            if (_animSet != null)
            {
                // Fill animations sequences dropdown list
                foreach (AnimationSequence animSequence in AnimationUserStore.Instance.AnimationSequences)
                {
                    AnimSeqSelectorItemVM selectorItemVM = new AnimSeqSelectorItemVM(animSequence);
                    AnimationSequenceSelector.AddItem(selectorItemVM);
                    // Select the animation sequence if it is binded to this shortcut
                    if (animSequence.Index == _animSet.BindedAnimSequence[shortcutIndex]?.AnimSequenceIndex)
                    {
                        AnimationSequenceSelector.SelectedIndex = AnimationSequenceSelector.ItemList.IndexOf(selectorItemVM);
                    }
                }

                // Set action on bind selection
                AnimationSequenceSelector.SetOnChangeAction(new Action<SelectorVM<AnimSeqSelectorItemVM>>(OnAnimationSequenceBindSelected));
            }
        }

        /// <summary>
        /// Method called by the SelectorVM when an item from the AnimationSequenceSelector is selected.
        /// </summary>
        private void OnAnimationSequenceBindSelected(SelectorVM<AnimSeqSelectorItemVM> selector)
        {
            if (selector.SelectedItem?.AnimationSequence == null) return;
            BindAnimationSequence(AnimationUserStore.Instance.AnimationSequences.Find(animation => animation == selector.SelectedItem.AnimationSequence));
        }

        /// <summary>
        /// Bind an animation sequence to the shortcut.
        /// </summary>
        private void BindAnimationSequence(AnimationSequence animSeq)
        {
            if (animSeq == null) return;
            AnimationUserStore.Instance.BindAnimation(_animSet, ShortcutIndex, Shortcut, animSeq.Index);
            // The shared formation preview plays this shortcut's animation - refresh its row.
            _animationVM.RefreshShortcutPreviewRow();
        }

        /// <summary>
        /// Refresh shortcut bindable animations list with given list.
        /// Keep previously selected animation if possible.
        /// </summary>
        public void Refresh(AnimationSet animSet, List<AnimSeqSelectorItemVM> newList)
        {
            int selectedIndex = -1;
            if (animSet != _animSet)
            {
                _animSet = animSet;
                selectedIndex = newList.FindIndex(x => x.AnimationSequence.Index == _animSet.BindedAnimSequence[ShortcutIndex]?.AnimSequenceIndex);

            }
            else
            {
                selectedIndex = AnimationUserStore.Instance.AnimationSequences.IndexOf(AnimationSequenceSelector.GetCurrentItem()?.AnimationSequence);

            }
            AnimationSequenceSelector.Refresh(newList, selectedIndex, null);
            AnimationSequenceSelector.SetOnChangeAction(OnAnimationSequenceBindSelected);
        }

        public string GetPreviewAnimationName()
        {
            AnimationSequence animSequence = AnimationSequenceSelector.GetCurrentItem()?.AnimationSequence;
            return animSequence != null && animSequence.Animations.Count > 0 ? animSequence.Animations[0].Name : null;
        }

        [UsedImplicitly]
        public void ExecuteHover()
        {
            int count = Math.Max(1, _animationVM.ShortcutBinders.Count);
            AL_FormationTableau.HoveredX = (ShortcutIndex + 0.5f) / count;
        }

		[UsedImplicitly]
		public void ExecuteUnhover()
        {
            int count = Math.Max(1, _animationVM.ShortcutBinders.Count);
            float ownX = (ShortcutIndex + 0.5f) / count;
            if (MathF.Abs(AL_FormationTableau.HoveredX - ownX) < 0.02f)
            {
                AL_FormationTableau.HoveredX = -1f;
            }
        }

        /// <summary>
        /// Play animation for real and exit menu.
        /// </summary>
        [UsedImplicitly]
        public void PlayAnimation()
        {
            AnimationRequestEmitter.Instance.RequestAnimationSequenceForTarget(AnimationSequenceSelector.GetCurrentItem()?.AnimationSequence, Agent.Main);
            _animationVM.CloseMenu();
        }
    }
}