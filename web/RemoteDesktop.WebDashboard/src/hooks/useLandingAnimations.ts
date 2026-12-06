import { useEffect, type RefObject } from 'react';
import gsap from 'gsap';
import { ScrollTrigger } from 'gsap/ScrollTrigger';

gsap.registerPlugin(ScrollTrigger);

export function useLandingAnimations(root: RefObject<HTMLElement | null>, disabled: boolean): void {
  useEffect(() => {
    if (disabled || !root.current) return;

    const context = gsap.context(() => {
      const heroItems = gsap.utils.toArray<HTMLElement>('[data-hero-reveal]');
      if (heroItems.length) {
        gsap.from(heroItems, {
          y: 26,
          autoAlpha: 0,
          duration: 0.9,
          stagger: 0.075,
          ease: 'power3.out',
          delay: 0.18,
          clearProps: 'transform,opacity,visibility'
        });
      }

      for (const element of gsap.utils.toArray<HTMLElement>('[data-reveal]')) {
        gsap.from(element, {
          y: 38,
          autoAlpha: 0,
          duration: 0.85,
          ease: 'power3.out',
          scrollTrigger: {
            trigger: element,
            start: 'top 88%',
            once: true
          }
        });
      }

      for (const element of gsap.utils.toArray<HTMLElement>('[data-parallax]')) {
        gsap.to(element, {
          yPercent: -5,
          ease: 'none',
          scrollTrigger: {
            trigger: element,
            start: 'top bottom',
            end: 'bottom top',
            scrub: 0.7
          }
        });
      }
    }, root.current ?? undefined);

    const refreshTimer = window.setTimeout(() => ScrollTrigger.refresh(), 700);
    const onLoad = () => ScrollTrigger.refresh();
    window.addEventListener('load', onLoad);

    return () => {
      window.clearTimeout(refreshTimer);
      window.removeEventListener('load', onLoad);
      context.revert();
    };
  }, [disabled, root]);
}
